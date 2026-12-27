using System.Numerics;
using LeagueVfxViewer.Models;
using LeagueVfxViewer.Source2;

namespace LeagueVfxViewer.Services;

public sealed partial class ParticleExport
{
    private static float BirthPhase(ParticleEmitterDefinition e) =>
        new[] { e.EmitterLifetime, e.ActiveDuration, e.Period }.Where(t => t > 0).DefaultIfEmpty(1).Min();

    private static bool Card(ParticleEmitterDefinition e) =>
        e.Primitive is ParticlePrimitive.CameraQuad or ParticlePrimitive.CameraUnitQuad or ParticlePrimitive.ArbitraryQuad
        && e.Mesh == null && e.Scb == null;

    private static bool ContinuousBirths(Emission? timing) =>
        timing is { Rate: > 0, Period: 0, Restart: 0 };

    internal static bool KeyedColor(ParticleEmitterDefinition e, Emission? timing) =>
        ContinuousBirths(timing) && !e.IsDistortion && !e.BlackMeshMask && e.BlendMode != ParticleBlendMode.Subtract &&
        e.BirthColor.Keys.Count > 1 && e.BirthColor.Keys.Any(k => k.Value != e.BirthColor.Keys[0].Value);

    internal static bool KeyedVelocity(ParticleEmitterDefinition e, Emission? timing) =>
        ContinuousBirths(timing) && e.BirthVelocity.Keys.Count > 1 && e.EmitRotations.Length == 0 &&
        e.Primitive is not (ParticlePrimitive.Ray or ParticlePrimitive.Beam or ParticlePrimitive.Trail) &&
        e.BirthVelocity.Keys.Any(k => k.Value != e.BirthVelocity.Keys[0].Value);

    internal static bool KeyedRadius(ParticleEmitterDefinition e, Emission? timing) =>
        timing is { Rate: > 0, Period: 0, Restart: 0 } && Card(e) && e.BirthScale.Keys.Count > 1 &&
        !IsStreak(e, SpawnConversion.Convert(e, 1)) && !AnchoredDebris(e, timing);

    internal static bool KeyedPosition(ParticleEmitterDefinition e, Emission? timing, bool native) =>
        (native || Card(e)) && e.Shape == ParticleSpawnShape.Point && e.EmitRotations.Length == 0 &&
        (e.Position.Keys.Count > 1 || e.EmitOffset.Keys.Count > 1) &&
        (native && HasBirthHeight(e) || timing is { Rate: > 0, Period: 0, Restart: 0 });

    private static Sprite BirthChannels(ParticleEmitterDefinition e, Emission timing, Sprite sprite, float scale)
    {
        // The simulator evaluates these curves against emitter time once at birth.
        // The ordinary radius operator still uses normalized particle age.
        var phase = BirthPhase(e);
        float Clock(float t) => timing.Delay + t * phase;
        static IEnumerable<float> Times(IEnumerable<ParticleKey<Vector3>> keys) =>
            keys.Select(k => k.Time).Where(t => t > 0 && t < 1).Append(0f).Append(1f).Distinct().Order();
        if (KeyedVelocity(e, timing))
        {
            // Each channel keeps its own probability bounds. Include sign
            // crossings so a reversed launch passes through zero spread.
            var times = Times(e.BirthVelocity.Keys).ToList();
            foreach (var (a, b) in e.BirthVelocity.Keys.Zip(e.BirthVelocity.Keys.Skip(1)))
                for (int axis = 0; axis < 3; axis++)
                    if (a.Value[axis] * b.Value[axis] < 0)
                    {
                        var t = float.Lerp(a.Time, b.Time, a.Value[axis] / (a.Value[axis] - b.Value[axis]));
                        if (t > 0 && t < 1) times.Add(t);
                    }
            var keys = times.Distinct().Order().Select(t =>
            {
                var s = SpawnConversion.Convert(e, scale, t);
                return new LaunchKey(Clock(t), s.VelocityMin, s.VelocityMax, s.SpeedMin, s.SpeedMax);
            }).DistinctBy(k => k.Time).ToArray();
            sprite = sprite with { Spawn = sprite.Spawn with { VelocityKeys = keys } };
        }
        if (KeyedColor(e, timing))
        {
            var colors = e.BirthColor.Keys.Select(k => k.Time).Where(t => t > 0 && t < 1)
                .Append(0f).Append(1f).Distinct().Order()
                .Select(t => (Clock(t), e.BirthColor.Evaluate(t, Vector4.Lerp))).ToArray();
            sprite = sprite with { BirthColors = colors };
        }
        if (sprite.BirthRadii.Count == 0 && KeyedRadius(e, timing))
        {
            float Size(float t)
            {
                var v = e.BirthScale.Evaluate(t, Vector3.Lerp);
                return sprite.AspectSheet && !e.UniformScale ? ParticleSheet.Extent(v) : Math.Abs(v.X);
            }
            var initial = Size(0);
            var factor = initial > 0 ? sprite.Radius / initial : scale *
                (sprite.RadiusKeys.Count > 0 ? 1 : Math.Abs(e.Scale.Evaluate(0, Vector3.Lerp).X));
            sprite = sprite with { BirthRadii = Times(e.BirthScale.Keys).Select(t => (Clock(t), Size(t) * factor)).ToArray() };
        }
        if (KeyedPosition(e, timing, sprite.Model != null))
        {
            // PositionMin/Max already include the first key. Preserve the original
            // random spread and translate its centre by the change since that key.
            float Mid(int axis)
            {
                var table = e.EmitOffset.Probabilities.ElementAtOrDefault(axis);
                if (table == null) return 1;
                return table.Keys.Count == 0 ? table.Constant :
                    (table.Keys.Min(k => k.Value) + table.Keys.Max(k => k.Value)) * .5f;
            }
            var multiplier = new Vector3(Mid(0), Mid(1), Mid(2));
            Vector3 Point(float t) => e.Position.Evaluate(t, Vector3.Lerp) +
                e.EmitOffset.Evaluate(t, Vector3.Lerp) * multiplier;
            var first = Point(0);
            var offsets = Times(e.Position.Keys.Concat(e.EmitOffset.Keys)).Select(t =>
            {
                var d = (Point(t) - first) * scale;
                return (Clock(t), new Vector3(d.X, -d.Z, d.Y));
            }).ToArray();
            if (offsets.Any(k => k.Item2 != Vector3.Zero)) sprite = sprite with { BirthOffsets = offsets };
        }
        return sprite;
    }

    // Match ParticleSimulator's velocity basis only when it is constant. Keep
    // streaks, turning launches and the specialized radial paths independent.
    // For pitched quads the normal is not velocity itself. A deterministic
    // ballistic path lets us reproduce the simulator's moving basis, including
    // the authored tilt and the texture's local +X up direction.
    internal static bool BallisticPlane(ParticleEmitterDefinition e, Emission? timing) =>
        e.Primitive == ParticlePrimitive.ArbitraryQuad && e.DirectionOriented && !e.GroundPlane &&
        MotionCard(e) && !HasSystemRotation(e) && !e.FollowOrientation && e.DragField == null &&
        timing != null && timing.Lifespan == timing.MaxLifespan && timing.LifetimeSeconds.Count == 0 &&
        e.BirthVelocity.Constant.LengthSquared() > 1e-8f &&
        (e.WorldAcceleration.Constant + e.Acceleration.Constant + e.BirthAcceleration.Constant) != Vector3.Zero &&
        e.Drag.Constant == 0 && e.Drag.Keys.Count == 0 && e.BirthDrag.Constant == Vector3.Zero &&
        e.BirthDrag.Keys.Count == 0 && e.BirthRotationVelocity.Constant == Vector3.Zero &&
        e.BirthRotationVelocity.Keys.Count == 0 && e.BirthRotation.Keys.Count == 0 &&
        e.BirthRotation.Probabilities.All(p => p.Keys.Count == 0) && e.Rotation.Keys.Count == 0 &&
        new[] { e.BirthVelocity, e.Velocity, e.Acceleration, e.BirthAcceleration, e.WorldAcceleration }
            .All(c => c.Keys.Count == 0 && c.Probabilities.Count == 0) &&
        !IsStreak(e, SpawnConversion.Convert(e, 1)) && !VelocityPlane(e);

    private static Sprite WithBallisticPlane(Sprite sprite, ParticleEmitterDefinition e, float life)
    {
        var angles = (FixedBirthAngles(e) + e.Rotation.Constant) * (MathF.PI / 180);
        var local = Quaternion.CreateFromYawPitchRoll(angles.Y, angles.X, angles.Z);
        var normals = new List<(float Time, Vector3 Normal)>();
        var rolls = new List<(float Time, float Scale)>();
        Vector3 Convert(Vector3 v) => new(v.X, -v.Z, v.Y);
        for (int i = 0; i <= 16; i++)
        {
            var t = i / 16f;
            var v = sprite.Spawn.VelocityMin + (sprite.Gravity + sprite.WorldGravity) * (life * t);
            if (v.LengthSquared() < 1e-8f) return sprite;
            var forward = Vector3.Normalize(new Vector3(v.X, v.Z, -v.Y));
            var up = Math.Abs(forward.Y) > .999f ? Vector3.UnitZ : Vector3.UnitY;
            var basis = Quaternion.CreateFromRotationMatrix(Matrix4x4.CreateWorld(Vector3.Zero, -forward, up)) * local;
            var normal = Convert(Vector3.Transform(Vector3.UnitZ, basis));
            var roll = PlaneAngle(normal, Convert(Vector3.Transform(Vector3.UnitX, basis))) * MathF.PI / 180;
            if (i > 0) roll = rolls[^1].Scale + MathF.IEEERemainder(roll - rolls[^1].Scale, MathF.Tau);
            normals.Add((t, normal));
            rolls.Add((t, roll));
        }
        return sprite with { Normal = normals[0].Normal, NormalKeys = normals, RotationDegrees = 0,
            RollKeys = rolls, ScreenZAligned = false };
    }

    internal static Quaternion? StraightFrame(ParticleEmitterDefinition e)
    {
        if (e.Primitive != ParticlePrimitive.ArbitraryQuad || !e.DirectionOriented || e.GroundPlane ||
            !Card(e) || e.Shape != ParticleSpawnShape.Point || e.EmitRotations.Length != 0 ||
            e.BirthVelocity.Keys.Count > 0 || e.BirthVelocity.Probabilities.Any(p => p.Keys.Count > 0) ||
            e.Velocity.Keys.Count > 0 || e.Velocity.Constant != Vector3.Zero ||
            new[] { e.BirthAcceleration, e.Acceleration, e.WorldAcceleration }.Any(c => c.Keys.Count > 0 || c.Constant != Vector3.Zero) ||
            IsStreak(e, SpawnConversion.Convert(e, 1)) || ForwardGroundCard(e)) return null;
        var v = e.BirthVelocity.Constant;
        for (int i = 0; i < Math.Min(3, e.BirthVelocity.Probabilities.Count); i++)
            v[i] *= e.BirthVelocity.Probabilities[i].Constant;
        if (v.LengthSquared() <= 1e-8f) return null;
        // The preview chooses the up vector after transforming the motion.
        // Return to local space because RotateSystem applies the basis later.
        var forward = Vector3.Normalize(Vector3.Transform(v, e.SystemRotation));
        var up = Math.Abs(forward.Y) > .999f ? Vector3.UnitZ : Vector3.UnitY;
        var frame = Quaternion.CreateFromRotationMatrix(Matrix4x4.CreateWorld(Vector3.Zero, -forward, up));
        return Quaternion.Conjugate(e.SystemRotation) * frame;
    }

    internal static bool HasSystemRotation(ParticleEmitterDefinition e) =>
        e.SystemRotation.X != 0 || e.SystemRotation.Y != 0 || e.SystemRotation.Z != 0;

    // Conjugate the League basis by the same Y-up -> Z-up map as spawn.
    private static Quaternion SourceBasis(Quaternion basis) => new(basis.X, -basis.Z, basis.Y, basis.W);

    private static Sprite RotateSystem(Sprite sprite, Quaternion basis)
    {
        var q = SourceBasis(basis);
        var matrix = Matrix4x4.CreateFromQuaternion(q);
        static float Snap(float x) => Math.Abs(x) < 1e-6f ? 0 : Math.Abs(Math.Abs(x) - 1) < 1e-6f ? Math.Sign(x) : x;
        Vector3 Axis(Vector3 v)
        {
            var a = Vector3.TransformNormal(v, matrix);
            return new(Snap(a.X), Snap(a.Y), Snap(a.Z));
        }
        var x = Axis(Vector3.UnitX);
        var y = Axis(Vector3.UnitY);
        var z = Axis(Vector3.UnitZ);
        Vector3 Turn(Vector3 v) => x*v.X + y*v.Y + z*v.Z;
        Vector3 Extent(Vector3 v) => Vector3.Abs(x)*v.X + Vector3.Abs(y)*v.Y + Vector3.Abs(z)*v.Z;
        // A signed axis permutation preserves independent random channels.
        // A general tilt mixes them, so project each sampled deviation.
        Distribution[] Channels(Distribution[] channels, bool signed)
        {
            if (channels.Length == 0) return [];
            var times = channels.SelectMany(c => c.Keys.Select(k => k.Time)).Distinct().Order().ToArray();
            return Enumerable.Range(0, 3).Select(i => new Distribution(times.Select(t =>
            {
                float Value(int j)
                {
                    var keys = channels[j].Keys;
                    for (int k = 1; k < keys.Count; k++)
                        if (t <= keys[k].Time)
                            return float.Lerp(keys[k-1].Scale, keys[k].Scale, (t - keys[k-1].Time) / (keys[k].Time - keys[k-1].Time));
                    return keys[^1].Scale;
                }
                var value = new Vector3(Value(0), Value(1), Value(2));
                var mapped = signed ? Turn(value) : x*x*value.X + y*y*value.Y + z*z*value.Z;
                return (t, mapped[i]);
            }).ToArray())).ToArray();
        }
        // Absolute matrix columns carry axis-aligned half-extents through the rotation.
        var s = sprite.Spawn;
        // RingWave generates radial position and speed separately from the
        // box offsets. Match its plane to the transformed local up vector.
        if (s.Geometry == SpawnGeometry.Ring && s.RingAngles == null && Math.Abs(z.Z) < .99999f)
        {
            // Compose roll then pitch, as SpawnDistribution.Sample does.
            var rollAngle = MathF.Asin(Math.Clamp(-z.Y, -1f, 1f));
            var pitch = Math.Abs(z.Y) > .99999f ? 0 : MathF.Atan2(z.X, z.Z);
            var tilt = new Vector3(rollAngle, pitch, 0) * (180 / MathF.PI);
            s = s with { RingAngles = (tilt, tilt) };
        }
        var p = Turn((s.PositionMin + s.PositionMax) * .5f);
        var dp = Extent((s.PositionMax - s.PositionMin) * .5f);
        var v = Turn((s.VelocityMin + s.VelocityMax) * .5f);
        var dv = Extent((s.VelocityMax - s.VelocityMin) * .5f);
        var normal = sprite.Normal is {} n ? Turn(n) : (Vector3?)null;
        var roll = sprite.RotationDegrees;
        if (sprite.Normal is {} original && normal is {} rotated)
        {
            var reference = Turn(PlaneReference(original));
            roll += PlaneAngle(rotated, reference);
        }
        return sprite with
        {
            Spawn = s with
            {
                PositionMin = p-dp, PositionMax = p+dp, VelocityMin = v-dv, VelocityMax = v+dv,
                VelocityKeys = s.VelocityKeys.Select(k =>
                {
                    var center = Turn((k.Min + k.Max) * .5f);
                    var extent = Extent((k.Max - k.Min) * .5f);
                    return k with { Min = center - extent, Max = center + extent };
                }).ToArray()
            },
            Gravity = Turn(sprite.Gravity),
            MotionForces = sprite.MotionForces.Select(k => (k.Time, Turn(k.Local), k.World)).ToArray(),
            RandomAcceleration = Channels(sprite.RandomAcceleration, true),
            DragFactors = Channels(sprite.DragFactors, false),
            Drag = x*x*sprite.Drag.X + y*y*sprite.Drag.Y + z*z*sprite.Drag.Z,
            BirthOffsets = sprite.BirthOffsets.Select(k => (k.Time, Turn(k.Offset))).ToArray(),
            Normal = normal, RotationDegrees = roll,
            ScreenZAligned = sprite.ScreenZAligned && z == Vector3.UnitZ,
            Ray = sprite.Ray is {} ray ? ray with { Axis = Turn(ray.Axis) } : null,
            Model = sprite.Model is {} model ? RotateModel(model, q) : null
        };
    }

    private static Vector3 PlaneReference(Vector3 normal) =>
        Math.Abs(normal.Z) > .99999f ? Vector3.UnitX : Vector3.Normalize(Vector3.UnitZ - normal * normal.Z);

    private static float PlaneAngle(Vector3 normal, Vector3 reference)
    {
        var zero = PlaneReference(normal);
        return MathF.Atan2(Vector3.Dot(Vector3.Cross(zero, reference), normal), Vector3.Dot(zero, reference)) * (180 / MathF.PI);
    }

    private static ModelRenderer RotateModel(ModelRenderer model, Quaternion root)
    {
        // Source QAngles are pitch, yaw, roll. Compose in that order's matrix
        // representation and keep consecutive curve keys on the same turn.
        const float rad = MathF.PI / 180;
        Vector3 Compose(Vector3 a)
        {
            var q = root * Quaternion.CreateFromAxisAngle(Vector3.UnitZ, a.Y * rad) *
                Quaternion.CreateFromAxisAngle(Vector3.UnitY, a.X * rad) * Quaternion.CreateFromAxisAngle(Vector3.UnitX, a.Z * rad);
            var m = Matrix4x4.CreateFromQuaternion(q);
            var h = MathF.Sqrt(m.M11*m.M11 + m.M12*m.M12);
            return new Vector3(MathF.Atan2(-m.M13, h),
                h > 1e-5f ? MathF.Atan2(m.M12, m.M11) : MathF.Atan2(-m.M21, m.M22),
                h > 1e-5f ? MathF.Atan2(m.M23, m.M33) : 0) / rad;
        }
        if (model.RotationKeys.Count > 0)
        {
            var keys = new List<(float Time, Vector3 Degrees)>();
            // Sample long turns before unwrapping so 360-degree keys do not
            // collapse to zero when converted back from a quaternion.
            var previous = model.RotationKeys[0];
            foreach (var key in model.RotationKeys)
            {
                var delta = Vector3.Abs(key.Degrees - previous.Degrees);
                var steps = Math.Clamp((int)MathF.Ceiling(Math.Max(delta.X, Math.Max(delta.Y, delta.Z)) / 30), 1, 96);
                for (int step = 1; step <= steps; step++)
                {
                    var t = step / (float)steps;
                    var angle = Compose(Vector3.Lerp(previous.Degrees, key.Degrees, t));
                    if (keys.Count > 0)
                        for (int i = 0; i < 3; i++)
                            angle[i] += 360 * MathF.Round((keys[^1].Degrees[i] - angle[i]) / 360);
                    keys.Add((float.Lerp(previous.Time, key.Time, t), angle));
                }
                previous = key;
            }
            return model with { RotationKeys = keys };
        }
        // Independent random angle channels cannot express correlated Euler
        // rotations. Preserve their ranges around the transformed centre.
        var center = Vector3.Zero;
        var spread = Vector3.Zero;
        for (int i = 0; i < model.Rotation.Count; i++)
        {
            var (lo, hi) = model.Rotation[i];
            center[i] = (lo + hi) * .5f;
            spread[i] = (hi - lo) * .5f;
        }
        var result = Compose(center);
        return model with { Rotation = Enumerable.Range(0, 3).Select(i => (result[i]-spread[i], result[i]+spread[i])).ToArray() };
    }
}
