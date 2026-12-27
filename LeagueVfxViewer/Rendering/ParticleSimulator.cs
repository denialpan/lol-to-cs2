using System.Numerics;
using LeagueVfxViewer.Models;

namespace LeagueVfxViewer.Rendering;

public sealed class ParticleSimulator
{
    private const int MaximumParticles = 100_000;
    private Random _random = new(0x1ee7c0de);
    private readonly List<Particle> _particles = [];
    private readonly List<EmitterState> _emitters = [];
    private float _time;
    private double _trailTurns;
    private float _trailRadius = 200;
    private Matrix4x4 _trailFrame = Matrix4x4.Identity;
    public TrailPath PreviewPath { get; set; }
    public TrailForwardAxis ForwardAxis { get; set; }
    private TrailForwardAxis _automaticAxis;
    public float TrailDegreesPerSecond { get; set; } = 180;

    public ParticleSystemDefinition? Definition { get; private set; }
    public ParticleAttachment Attachment { get; set; }
    public bool IsPaused { get; set; }
    public bool PlayChildren { get; set; } = true;
    public float ReplayInterval { get; set; }
    internal event Action? Replayed;
    public float PlaybackSpeed { get; set; } = 1;
    public Vector3 AttachmentOrigin { get; set; }
    public int AttachmentJoint { get; set; } = -1;
    public Matrix4x4[] JointWorld { get; set; } = [];
    public int ParticleCount => _particles.Count;

    public void SetDefinition(ParticleSystemDefinition? definition)
    {
        Definition = definition;
        _automaticAxis = definition?.InferTrailAxis() ?? TrailForwardAxis.Y;
        Restart();
    }

    public void Restart()
    {
        _random = new Random(0x1ee7c0de);
        _particles.Clear();
        _emitters.Clear();
        _time = 0;
        _trailTurns = 0;
        _trailFrame = Matrix4x4.Identity;
        if (PreviewPath != TrailPath.Stationary) AdvanceTrail(0);
        if (Definition is null) return;
        _emitters.AddRange(Definition.Emitters.Select(emitter => new EmitterState(emitter, Definition)));
        foreach (var state in _emitters)
            if (state.Definition.Trail != null) state.PreviousAnchor = Anchor(state);
    }

    public void Update(float elapsedSeconds)
    {
        if (IsPaused || Definition is null) return;
        foreach (var state in _emitters) state.AddedThisUpdate = 0;
        var remaining = Math.Clamp(elapsedSeconds * PlaybackSpeed, 0, 0.2f);
        while (remaining > 0)
        {
            if (ReplayInterval > 0 && _time >= ReplayInterval)
            {
                Restart();
                Replayed?.Invoke();
                if (IsPaused) break;
            }
            var step = Math.Min(remaining, 1f / 60f);
            Simulate(step);
            remaining -= step;
        }
    }

    public IReadOnlyList<ParticleRenderBatch> BuildRenderBatches(Vector3 cameraRight, Vector3 cameraUp)
    {
        if (Definition is null) return [];
        var batches = new List<ParticleRenderBatch>();
        foreach (var group in _particles.GroupBy(p => p.State))
        {
            var emitter = group.Key.Definition;
            if (emitter.Disabled || !emitter.ViewerEnabled || (emitter.IsDistortion && !emitter.CanDistort) ||
                emitter.Primitive == ParticlePrimitive.NonRenderable) continue;
            var rendered = new List<ParticleRenderParticle>();
            foreach (var particle in group)
            {
                var age = Math.Clamp(particle.Age / particle.Lifetime, 0, 1);
                var scale = particle.BirthScale * emitter.Scale.Evaluate(age, Vector3.Lerp);
                if (emitter.UniformScale) scale = new Vector3(scale.X);
                var color = particle.BirthColor * emitter.Color.Evaluate(age, Vector4.Lerp);
                var angles = (particle.BirthRotation + particle.BirthRotationVelocity * particle.Age +
                              emitter.Rotation.Evaluate(age, Vector3.Lerp)) * (MathF.PI / 180f);
                var rotation = angles.X;
                var direction = Vector3.Transform(particle.Motion, particle.Basis) + particle.WorldVelocity;
                var localRotation = Quaternion.CreateFromYawPitchRoll(angles.Y, angles.X, angles.Z);
                var orientation = particle.Basis * localRotation;
                if (emitter.DirectionOriented && emitter.Primitive != ParticlePrimitive.Ray)
                {
                    var x = Vector3.Dot(direction, cameraRight);
                    var y = Vector3.Dot(direction, cameraUp);
                    var speedSquared = x*x + y*y;
                    if (speedSquared > 1e-8f) rotation = MathF.Atan2(-x, y);
                    if (emitter.OutwardDebris)
                    {
                        rotation += MathF.PI;
                        scale.X *= ParticleEmitterDefinition.DebrisWidth;
                    }
                    // Local Y follows screen-space motion. Damping shortens the
                    // streak without changing the authored width or trajectory.
                    if (!emitter.UniformScale && emitter.Primitive is ParticlePrimitive.CameraQuad or ParticlePrimitive.CameraUnitQuad &&
                        emitter.DirectionVelocityScale > 0 && float.IsFinite(emitter.DirectionVelocityScale))
                        scale.Y *= Math.Max(1, MathF.Sqrt(speedSquared) * emitter.DirectionVelocityScale);
                    if (direction.LengthSquared() > 1e-8f)
                    {
                        var forward = Vector3.Normalize(direction);
                        var up = Math.Abs(forward.Y) > 0.999f ? Vector3.UnitZ : Vector3.UnitY;
                        // The wave's second axis runs along the wake. Keep the
                        // heading at birth even when the projectile turns away.
                        if (particle.State.SideWave)
                        {
                            var heading = Vector3.Transform(Vector3.UnitZ, particle.Basis);
                            if (Math.Abs(Vector3.Dot(heading, forward)) < .999f) up = heading;
                        }
                        orientation = Quaternion.CreateFromRotationMatrix(Matrix4x4.CreateWorld(Vector3.Zero, -forward, up));
                        // Direction sets the frame. The authored pitch still turns
                        // the quad's long axis into the direction of travel.
                        if (emitter.Primitive == ParticlePrimitive.ArbitraryQuad)
                            orientation *= localRotation;
                    }
                }
                var animatedFrame = emitter.FrameRate > 0 ? (int)(particle.Age * emitter.FrameRate) : 0;
                var frame = (emitter.StartFrame + particle.FrameOffset + animatedFrame) %
                            Math.Max(1, Math.Min(emitter.FrameCount, emitter.AtlasColumns * emitter.AtlasRows));
                var position = particle.Origin + Vector3.Transform(particle.Position, particle.Basis);
                if (emitter.TrailOrigin is {} baseOffset)
                {
                    var start = particle.Origin + Vector3.Transform(baseOffset, particle.Basis);
                    var span = position - start;
                    if (span.LengthSquared() < 1e-8f) continue;
                    var axis = Vector3.Normalize(span);
                    var up = Math.Abs(axis.Y) > .999f ? Vector3.UnitZ : Vector3.UnitY;
                    orientation = Quaternion.CreateFromRotationMatrix(Matrix4x4.CreateWorld(Vector3.Zero, -axis, up));
                    position = start;
                    scale = new Vector3(2 * scale.X, span.Length(), 0);
                }
                rendered.Add(new ParticleRenderParticle(
                    position,
                    new Vector2(scale.X, scale.Y),
                    color,
                    rotation,
                    frame) { Orientation = orientation, Direction = direction, RayGap = scale.Z,
                        AgeFraction = age, Lifetime = particle.Lifetime, BirthRandom = particle.BirthRandom,
                        TrailDistance = particle.TrailDistance, TrailTiling = particle.TrailTiling });
            }
            if (rendered.Count > 0) batches.Add(new ParticleRenderBatch(emitter, rendered));
        }

        // Preserve emission and random draw order. Sort only the completed draw list.
        return batches.Count < 2 ? batches : batches.OrderBy(b => b.Emitter.RenderPass).ToArray();
    }

    public void SetTrailRadius(float radius)
    {
        if (!float.IsFinite(radius) || radius <= 0) throw new ArgumentOutOfRangeException(nameof(radius));
        if (_trailRadius == radius) return;
        _trailRadius = radius;
        if (PreviewPath == TrailPath.Stationary) return;

        // Move the live effect with its head. A slider drag must not count as
        // distance traveled, add a radial segment, or restart playback.
        var previous = _trailFrame.Translation;
        AdvanceTrail(0);
        var delta = _trailFrame.Translation - previous;
        foreach (var particle in _particles)
        {
            particle.Origin += delta;
            particle.LastAnchor += delta;
        }
        foreach (var state in _emitters)
        {
            if (state.PreviousAnchor is not {} anchor) continue;
            anchor.Translation += delta;
            state.PreviousAnchor = anchor;
        }
    }

    private void AdvanceTrail(float elapsed)
    {
        _trailTurns = (_trailTurns + elapsed * TrailDegreesPerSecond / 360d) % 1;
        Vector3 position, tangent;
        if (PreviewPath == TrailPath.Circle)
        {
            var (sin, cos) = MathF.SinCos((float)_trailTurns * MathF.Tau);
            position = new Vector3(cos, 0, -sin);
            tangent = new Vector3(-sin, 0, -cos);
        }
        else
        {
            // Use the outgoing edge at a corner so the heading never cuts diagonally.
            var side = ((float)_trailTurns * 4 + .5f) % 4;
            var along = 2 * (side - (int)side) - 1;
            (position, tangent) = (int)side switch
            {
                0 => (new Vector3(1, 0, -along), -Vector3.UnitZ),
                1 => (new Vector3(-along, 0, -1), -Vector3.UnitX),
                2 => (new Vector3(-1, 0, along), Vector3.UnitZ),
                _ => (new Vector3(along, 0, 1), Vector3.UnitX)
            };
        }

        // CreateWorld aligns local -Z with forward. Keep the projectile's
        // local +Z upright while local +Y follows the path tangent.
        _trailFrame = EffectiveTrailAxis == TrailForwardAxis.Y
            ? Matrix4x4.CreateWorld(position * _trailRadius, -Vector3.UnitY, tangent)
            : Matrix4x4.CreateWorld(position * _trailRadius, -tangent, Vector3.UnitY);
    }

    private TrailForwardAxis EffectiveTrailAxis => ForwardAxis == TrailForwardAxis.Auto ? _automaticAxis : ForwardAxis;

    internal void Step(float elapsed)
    {
        foreach (var state in _emitters) state.AddedThisUpdate = 0;
        Simulate(elapsed);
    }

    private void Simulate(float elapsed)
    {
        _time += elapsed;
        if (PreviewPath != TrailPath.Stationary) AdvanceTrail(elapsed);
        _emitters.RemoveAll(state => state.Parent != null && (_time > state.Expires ||
            state.Source is { } source && source.Age >= source.Lifetime && !state.OnDeath && state.SingleEmitted));
        for (int i = 0; i < _emitters.Count; i++)
        {
            var state = _emitters[i];
            var emitter = state.Definition;
            if (emitter.Disabled || !emitter.ViewerEnabled) continue;
            if (emitter.Trail != null)
            {
                var current = Anchor(state);
                state.StartAnchor = state.PreviousAnchor ?? current;
                state.PreviousAnchor = current;
                state.StepDistance = Vector3.Distance(state.StartAnchor.Translation, current.Translation);
                state.Distance += state.StepDistance;
            }
            var localTime = _time - state.Start - emitter.StartDelay;
            if (localTime < 0 || _time >= emitter.StopTime) continue;
            // Keep sampling the moving root beyond a short dash's emission window.
            var sustainTrail = PreviewPath != TrailPath.Stationary && state.Source == null &&
                emitter.Primitive == ParticlePrimitive.Trail && !emitter.SingleParticle && !emitter.SinglePulse;
            if (!sustainTrail && !emitter.Loop && emitter.EmitterLifetime > 0 && localTime > emitter.EmitterLifetime) continue;
            if (emitter.ActiveDuration > 0 && emitter.Period > 0 && localTime % emitter.Period >= emitter.ActiveDuration) continue;
            if (emitter.ActiveDuration > 0 && emitter.Period <= 0 && localTime >= emitter.ActiveDuration) continue;
            var cycleLength = emitter.Period > 0 ? emitter.Period : emitter.EmitterLifetime;
            var cycle = emitter.Loop && cycleLength > 0
                ? (int)(localTime / cycleLength)
                : 0;
            if (cycle != state.Cycle)
            {
                state.Cycle = cycle;
                state.BurstEmitted = false;
                state.SingleEmitted = false;
                state.EmissionAccumulator = 0;
            }

            if (!state.BurstEmitted && emitter.BurstCount > 0)
            {
                Spawn(state, emitter.BurstCount);
                state.BurstEmitted = true;
            }

            if (emitter.SingleParticle || emitter.SinglePulse)
            {
                if (!state.SingleEmitted)
                {
                    Spawn(state, emitter.SinglePulse ? 1 : Math.Max(1, (int)emitter.Rate));
                    state.SingleEmitted = true;
                }
                continue;
            }

            state.EmissionAccumulator += Math.Max(0, emitter.Rate) * elapsed;
            var count = (int)state.EmissionAccumulator;
            if (count > 0)
            {
                state.EmissionAccumulator -= count;
                Spawn(state, count, elapsed);
            }

        }

        for (var index = _particles.Count - 1; index >= 0; index--)
        {
            var particle = _particles[index];
            var step = Math.Min(elapsed - particle.BirthDelay, particle.Lifetime - particle.Age);
            particle.BirthDelay = 0;
            particle.Age = Math.Min(particle.Age + step, particle.Lifetime);

            var age = particle.Age / particle.Lifetime;
            var anchor = Anchor(particle.State);
            particle.Origin += (anchor.Translation - particle.LastAnchor) * particle.Emitter.BindWeight.Evaluate(age, float.Lerp);
            particle.LastAnchor = anchor.Translation;
            if (particle.Emitter.FollowOrientation || particle.State.ProjectileStrip)
                particle.Basis = EmitterBasis(particle.State, anchor);
            particle.WorldVelocity += particle.Emitter.WorldAcceleration.Evaluate(age, Vector3.Lerp) * step;
            particle.Origin += particle.WorldVelocity * step;
            var acceleration = particle.BirthAcceleration + particle.Emitter.Acceleration.Evaluate(age, Vector3.Lerp);
            particle.Velocity += acceleration * step;
            var drag = Math.Max(0, particle.Emitter.Drag.Evaluate(age, float.Lerp));
            if (particle.Emitter.DragField is {} field &&
                Vector3.DistanceSquared(particle.Position, field.Center) <= field.Radius * field.Radius)
                drag += field.Strength;
            var damping = particle.BirthDrag + new Vector3(drag);
            if (damping != Vector3.Zero)
                particle.Velocity *= new Vector3(MathF.Exp(-damping.X * step),
                    MathF.Exp(-damping.Y * step), MathF.Exp(-damping.Z * step));
            particle.Motion = particle.Velocity + particle.Emitter.Velocity.Evaluate(age, Vector3.Lerp);
            particle.Position += particle.Motion * step;
            if (particle.Age >= particle.Lifetime)
            {
                if (particle.Emitter.EmitOnDeath) SpawnChildren(particle);
                _particles.RemoveAt(index);
            }
        }
    }

    private void Spawn(EmitterState state, int requestedCount, float elapsed = 0)
    {
        var emitter = state.Definition;
        var count = Math.Min(requestedCount, MaximumParticles - _particles.Count);
        if (emitter.Trail is { MaxAddedPerFrame: > 0 } limited)
        {
            count = Math.Min(count, limited.MaxAddedPerFrame - state.AddedThisUpdate);
            state.AddedThisUpdate += count;
        }
        for (var index = 0; index < count; index++)
        {
            var phaseDuration = new[] { emitter.EmitterLifetime, emitter.ActiveDuration, emitter.Period }
                .Where(value => value > 0).DefaultIfEmpty(1).Min();
            var random = NextFloat();
            var anchor = Anchor(state);
            var fraction = 1f;
            if (emitter.Trail != null && elapsed > 0 && emitter.Rate > 0)
            {
                // Place each birth at its rate crossing, including fractional carry between steps.
                fraction = Math.Clamp(1 - (count - 1 - index + state.EmissionAccumulator) / (emitter.Rate * elapsed), 0, 1);
                var rotation = Quaternion.Slerp(RotationOf(state.StartAnchor), RotationOf(anchor), fraction);
                var position = Vector3.Lerp(state.StartAnchor.Translation, anchor.Translation, fraction);
                anchor = Matrix4x4.CreateFromQuaternion(rotation);
                anchor.Translation = position;
            }
            var emitterAge = Math.Max(0, _time - state.Start - emitter.StartDelay - elapsed * (1 - fraction)) / phaseDuration;
            if (emitter.Loop) emitterAge %= 1;
            var basePosition = emitter.Position.Evaluate(emitterAge, Vector3.Lerp);
            float SampleFloat(ParticleCurve<float> curve) =>
                curve.Evaluate(emitterAge,float.Lerp) * curve.Multiplier(0,_random);
            Vector3 Sample(ParticleCurve<Vector3> curve) => curve.Evaluate(emitterAge,Vector3.Lerp) *
                new Vector3(curve.Multiplier(0,_random),curve.Multiplier(1,_random),curve.Multiplier(2,_random));
            var sampledLife = SampleFloat(emitter.ParticleLifetime);
            var lifetime = emitter.SingleParticle && sampledLife == -1 ? float.PositiveInfinity : Math.Max(0.016f, sampledLife);
            var (offset, turn) = SampleShape(emitter);
            offset += Sample(emitter.EmitOffset);
            foreach (var (axis, angle) in emitter.EmitRotations)
                if (axis.LengthSquared() > 1e-8f)
                    turn = Quaternion.CreateFromAxisAngle(Vector3.Normalize(axis), SampleFloat(angle) * MathF.PI / 180f) * turn;
            var launch = emitter.PreviewTimedSpawn?.Invoke(_random, index, emitterAge) ?? emitter.PreviewSpawn?.Invoke(_random, index);
            var particle = new Particle
            {
                BirthDelay = emitter.Trail == null ? 0 : elapsed * fraction,
                State = state,
                Origin = anchor.Translation,
                LastAnchor = anchor.Translation,
                Basis = EmitterBasis(state, anchor),
                Position = basePosition + (launch?.Position ?? Vector3.Transform(offset, turn)),
                Velocity = launch?.Velocity ?? Vector3.Transform(Sample(emitter.BirthVelocity), turn),
                BirthAcceleration = Vector3.Transform(Sample(emitter.BirthAcceleration), turn),
                BirthDrag = Vector3.Max(Vector3.Zero, Sample(emitter.BirthDrag)),
                BirthScale = Sample(emitter.BirthScale),
                BirthColor = emitter.BirthColor.Evaluate(emitterAge, Vector4.Lerp),
                BirthRotation = Sample(emitter.BirthRotation),
                BirthRotationVelocity = Sample(emitter.BirthRotationVelocity),
                FrameOffset = emitter.RandomStartFrame ? (int)(random * Math.Max(1, emitter.FrameCount)) : 0,
                BirthRandom = random,
                Lifetime = lifetime,
                Sequence = state.NextSequence++
            };
            if (emitter.Trail is {} trail)
            {
                var tile = Sample(trail.Tiling);
                particle.TrailTiling = new(tile.X, tile.Y);
                particle.TrailDistance = state.Distance - (1 - fraction) * state.StepDistance;
            }
            _particles.Add(particle);
            if (!emitter.EmitOnDeath) SpawnChildren(particle);
        }
    }

    private void SpawnChildren(Particle particle)
    {
        var emitter = particle.Emitter;
        if (!PlayChildren || emitter.Children.Length == 0 || particle.State.Depth >= 12 ||
            NextFloat() >= emitter.ChildProbability.Evaluate(particle.Age / particle.Lifetime, float.Lerp)) return;
        foreach (var link in emitter.Children)
        {
            if (link.System is not {} child) continue;
            var ancestor = particle.State;
            while (ancestor != null && ancestor.System.PathHash != child.PathHash) ancestor = ancestor.Parent;
            if (ancestor != null) continue;
            foreach (var nested in child.Emitters)
            {
                if (_emitters.Count >= 2048) return;
                var duration = nested.EmitterLifetime > 0 ? nested.EmitterLifetime :
                    emitter.EmitOnDeath ? 10f : particle.Lifetime;
                // A live trail stops producing points when its moving source
                // expires. Already emitted points keep their own lifetimes.
                if (!emitter.EmitOnDeath && nested.Rate > 0 && !nested.SingleParticle &&
                    child.Emitters.Any(e => !e.Disabled && e.Primitive == ParticlePrimitive.Trail))
                    duration = Math.Min(duration, particle.Lifetime - nested.StartDelay);
                _emitters.Add(new EmitterState(nested, child)
                {
                    Source = particle, Parent = particle.State, Start = _time,
                    Depth = particle.State.Depth + 1, OnDeath = emitter.EmitOnDeath,
                    Expires = _time + nested.StartDelay + duration
                });
            }
        }
    }

    private Matrix4x4 Anchor(EmitterState state)
    {
        if (state.Source is {} source)
        {
            var transform = Matrix4x4.CreateFromQuaternion(source.Basis);
            transform.Translation = source.Origin + Vector3.Transform(source.Position, source.Basis);
            return transform;
        }
        var emitter = state.Definition;
        int joint = emitter.JointIndex >= 0 ? emitter.JointIndex : AttachmentJoint;
        if (Attachment == ParticleAttachment.Caster && (uint)joint < JointWorld.Length)
            return PreviewPath == TrailPath.Stationary ? JointWorld[joint] : JointWorld[joint] * _trailFrame;
        var root = PreviewPath == TrailPath.Stationary ? Matrix4x4.Identity : _trailFrame;
        root.Translation += AttachmentPosition();
        return root;
    }

    // The authored frame is local to the effect. Only the additional attachment
    // rotation depends on the emitter's local/follow flags.
    private Quaternion EmitterBasis(EmitterState state, Matrix4x4 anchor)
    {
        var emitter = state.Definition;
        if (!emitter.LocalOrientation && !emitter.FollowOrientation) return emitter.SystemRotation;
        var basis = RotationOf(anchor) * emitter.SystemRotation;
        if (PreviewPath == TrailPath.Stationary) return basis;
        var yForward = EffectiveTrailAxis == TrailForwardAxis.Y;
        return (state.SideWave && yForward) || (state.ProjectileStrip && !yForward)
            ? basis * SwapForwardAxes : basis;
    }

    private static Quaternion RotationOf(Matrix4x4 transform) =>
        Matrix4x4.Decompose(transform, out _, out var rotation, out _) && rotation.LengthSquared() > 1e-8f
            ? Quaternion.Normalize(rotation) : Quaternion.Identity;

    private Vector3 AttachmentPosition() => Attachment switch
    {
        ParticleAttachment.Projectile => AttachmentOrigin + new Vector3(MathF.Sin(_time * 0.8f) * 150f, 30f, 0),
        ParticleAttachment.Target => AttachmentOrigin + new Vector3(250, 0, 0),
        _ => AttachmentOrigin
    };

    private (Vector3 Offset, Quaternion Turn) SampleShape(ParticleEmitterDefinition emitter)
    {
        var fill = emitter.FillShape;
        var radius = emitter.ShapeRadius;
        switch (emitter.Shape)
        {
            case ParticleSpawnShape.Ring:
                return (new Vector3(fill ? radius * SignedFloat() : radius, emitter.ShapeHeight * NextFloat(), 0),
                    Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Tau * NextFloat()));
            case ParticleSpawnShape.Sphere:
                return (Vector3.UnitX * radius * (fill ? NextFloat() : 1),
                    Quaternion.CreateFromAxisAngle(Vector3.UnitZ, MathF.Tau * NextFloat()) *
                    Quaternion.CreateFromAxisAngle(Vector3.UnitY, MathF.Tau * NextFloat()));
            case ParticleSpawnShape.Box:
                return (new Vector3(SignedFloat(), SignedFloat(), fill ? SignedFloat() : 1) * emitter.ShapeExtents,
                    fill ? Quaternion.Identity : Quaternion.CreateFromYawPitchRoll(
                        _random.Next(4) * MathF.PI / 2, 0, _random.Next(4) * MathF.PI / 2));
            default:
                return (Vector3.Zero, Quaternion.Identity);
        }
    }

    private float SignedFloat() => NextFloat() * 2 - 1;
    private float NextFloat() => _random.NextSingle();

    // The side waves use local -Z for their rear offset, while the projectile
    // uses +Y forward. Swap Y/Z and reverse X to keep a right-handed frame.
    private static readonly Quaternion SwapForwardAxes = Quaternion.Normalize(new Quaternion(0, 1, 1, 0));

    private sealed class EmitterState(ParticleEmitterDefinition definition, ParticleSystemDefinition system)
    {
        private readonly ProjectileCard _card = definition.CardFor(system.PathHash);
        public bool ProjectileStrip => _card == ProjectileCard.Strip;
        public bool SideWave => _card == ProjectileCard.SideWave;
        public ParticleSystemDefinition System { get; } = system;
        public EmitterState? Parent { get; init; }
        public Particle? Source { get; init; }
        public int Depth { get; init; }
        public bool OnDeath { get; init; }
        public float Start { get; init; }
        public float Expires { get; init; }
        public ParticleEmitterDefinition Definition { get; } = definition;
        public float EmissionAccumulator { get; set; }
        public bool BurstEmitted { get; set; }
        public bool SingleEmitted { get; set; }
        public int Cycle { get; set; }
        public long NextSequence { get; set; }
        public Matrix4x4? PreviousAnchor;
        public Matrix4x4 StartAnchor;
        public float StepDistance, Distance;
        public int AddedThisUpdate;
    }

    private sealed class Particle
    {
        public required EmitterState State { get; init; }
        public ParticleEmitterDefinition Emitter => State.Definition;
        public Vector3 Position;
        public Vector3 Origin, LastAnchor, Motion, WorldVelocity;
        public Quaternion Basis;
        public Vector3 Velocity;
        public Vector3 BirthAcceleration;
        public Vector3 BirthDrag;
        public Vector3 BirthScale;
        public Vector4 BirthColor;
        public Vector3 BirthRotation;
        public Vector3 BirthRotationVelocity;
        public int FrameOffset;
        public float BirthRandom;
        public long Sequence;
        public float Age;
        public float BirthDelay, TrailDistance;
        public Vector2 TrailTiling;
        public float Lifetime;
    }
}
