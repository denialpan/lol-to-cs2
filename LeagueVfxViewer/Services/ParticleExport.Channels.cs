using System.Numerics;
using LeagueVfxViewer.Models;
using LeagueVfxViewer.Source2;

namespace LeagueVfxViewer.Services;

public sealed partial class ParticleExport
{
    private static Distribution[] TurnChannels(Distribution[] values, bool signed) =>
        values.Length == 0 ? [] : [signed ? new(values[1].Keys.Select(k => (k.Time, -k.Scale)).ToArray()) : values[1],
            values[0], values[2]];

    internal static Distribution Samples(ParticleCurve<float>? table, Func<float, float> convert)
    {
        var times = (table?.Keys ?? []).Select(k => k.Time).Where(t => t > 0 && t < 1)
            .Append(0f).Append(1f).Distinct().Order();
        return new(times.Select(t => (t, convert(table?.Evaluate(t, float.Lerp) ?? 1))).ToArray());
    }

    private static Distribution Combine(ParticleCurve<float>? first, ParticleCurve<float>? second, Func<float, float, float> map)
    {
        var times = (first?.Keys ?? []).Concat(second?.Keys ?? []).Select(k => k.Time)
            .Where(t => t > 0 && t < 1).Append(0f).Append(1f).Distinct().Order();
        return new(times.Select(t => (t, map(first?.Evaluate(t, float.Lerp) ?? 1,
            second?.Evaluate(t, float.Lerp) ?? 1))).ToArray());
    }

    internal static bool CertainTrigger(ParticleEmitterDefinition e) =>
        e.ChildProbability.Probabilities.Count == 0 &&
        e.ChildProbability.Evaluate(e.EmitOnDeath ? 1 : 0, float.Lerp) >= 1;

    internal static bool CanReceiveEvent(ParticleEmitterDefinition e, Emission timing) =>
        timing is { Burst: > 0, Rate: 0, Delay: 0, Restart: 0, Persistent: false } &&
        e.Primitive != ParticlePrimitive.Ray && SpawnConversion.Convert(e, 1).Geometry == SpawnGeometry.Box;

    internal static bool CanScheduleDelayedBirth(ParticleEmitterDefinition parent, Emission trigger,
        ParticleEmitterDefinition child, Emission timing) =>
        !parent.EmitOnDeath && CertainTrigger(parent) &&
        trigger is { Burst: > 0, Rate: 0, Restart: 0, Persistent: false } &&
        timing.Delay > 0 && CanReceiveEvent(child, timing with { Delay = 0 }) &&
        (long)trigger.Burst * timing.Burst <= 65535 &&
        SpawnConversion.Convert(parent, 1) is { Geometry: SpawnGeometry.Box } origin &&
        origin.PositionMin == Vector3.Zero && origin.PositionMax == Vector3.Zero;

    internal static bool Ribbon(ParticleEmitterDefinition e, Emission timing) =>
        e.Primitive == ParticlePrimitive.Trail && (timing.Burst > 1 || timing.Rate > 0);

    // One predictable parent gives a continuous trail a single moving origin.
    // Do not merge independent trails from multiple particles into one rope.
    internal static bool CanFollowParent(ParticleEmitterDefinition parent, Emission trigger,
        ParticleEmitterDefinition child, Emission timing) =>
        !parent.EmitOnDeath && CertainTrigger(parent) &&
        parent.Children.Any(link => link.System is {} system && system.Emitters.Contains(child) &&
            system.Emitters.Any(e => !e.Disabled && e.Primitive == ParticlePrimitive.Trail)) &&
        trigger is { Burst: 1, Rate: 0, Restart: 0, Persistent: false } &&
        trigger.MaxLifespan == trigger.Lifespan && trigger.LifetimeSeconds.Count == 0 &&
        timing is { Burst: 0, Rate: > 0, Restart: 0, Period: 0, Delay: 0, Persistent: false } &&
        timing.LifetimeSeconds.Count == 0 && child.Children.Length == 0 &&
        child.Primitive is ParticlePrimitive.Trail or ParticlePrimitive.CameraQuad or ParticlePrimitive.CameraUnitQuad &&
        child.BindWeight.Constant == 0 && child.BindWeight.Keys.Count == 0 &&
        SpawnConversion.Convert(child, 1) is { Geometry: SpawnGeometry.Box } spawn &&
        spawn.PositionMin == Vector3.Zero && spawn.PositionMax == Vector3.Zero;

    // Rotation and angular speed are drawn on the emitter clock. The additive
    // rotation curve is evaluated on each particle's independent lifetime.
    private static Sprite MapRoll(Sprite sprite, ParticleEmitterDefinition e, Emission timing, int axis)
    {
        const float radians = MathF.PI / 180;
        var start = e.Rotation.Evaluate(0, Vector3.Lerp)[axis];
        var rotation = e.BirthRotation.Probabilities.ElementAtOrDefault(axis);
        var speed = e.BirthRotationVelocity.Probabilities.ElementAtOrDefault(axis);
        var roll = e.BirthRotation.Evaluate(0, Vector3.Lerp)[axis];
        var spin = e.BirthRotationVelocity.Evaluate(0, Vector3.Lerp)[axis];
        bool Keyed(ParticleCurve<Vector3> c) => ContinuousBirths(timing) && c.Keys.Count > 1 &&
            c.Keys.Any(k => k.Value[axis] != c.Keys[0].Value[axis]);
        (float Time, float Scale)[] Clock(ParticleCurve<Vector3> c) => c.Keys.Select(k => k.Time)
            .Where(t => t > 0 && t < 1).Append(0f).Append(1f).Distinct().Order()
            .Select(t => (timing.Delay + BirthPhase(e) * t, c.Evaluate(t, Vector3.Lerp)[axis] * radians)).ToArray();
        var keyedRoll = Keyed(e.BirthRotation);
        var keyedSpin = Keyed(e.BirthRotationVelocity);
        var animated = e.Rotation.Keys.Any(k => k.Value[axis] != start);
        var integrate = animated && !keyedSpin && sprite.SpinDegrees.Min == sprite.SpinDegrees.Max &&
            timing.Lifespan == timing.MaxLifespan && timing.LifetimeSeconds.Count == 0;
        return sprite with
        {
            BirthRollKeys = keyedRoll ? Clock(e.BirthRotation) : [],
            BirthSpinKeys = keyedSpin ? Clock(e.BirthRotationVelocity) : [],
            BirthAngleOffset = keyedRoll ? start * radians : 0,
            RollDistribution = keyedRoll ? Samples(rotation, v => v).Keys :
                rotation != null && (rotation.Keys.Count > 2 || start != 0)
                    ? Samples(rotation, v => (roll * v + start) * radians).Keys : [],
            SpinDistribution = keyedSpin ? Samples(speed, v => v).Keys : !integrate && speed is { Keys.Count: > 2 }
                ? Samples(speed, v => spin * v * radians).Keys : [],
            RollKeys = animated ? e.Rotation.Keys.Select(k => k.Time).Where(t => t > 0 && t < 1)
                .Append(0f).Append(1f).Distinct().Order().Select(t => (t,
                    (e.Rotation.Evaluate(t, Vector3.Lerp)[axis] - start +
                    (integrate ? sprite.SpinDegrees.Min * t * timing.Lifespan : 0)) * radians)).ToArray() : [],
            SpinDegrees = integrate ? default : sprite.SpinDegrees
        };
    }

    internal static bool VariesOverLife(ParticleCurve<Vector3> c) =>
        c.Keys.Count > 1 && c.Keys.Any(k => k.Value != c.Keys[0].Value);

    internal static bool MotionCard(ParticleEmitterDefinition e) =>
        Card(e) && e.Shape == ParticleSpawnShape.Point && e.EmitRotations.Length == 0 &&
        !e.OutwardDebris && !e.IsDistortion && !e.SingleGroundPulse;

    internal static bool CanMapVelocity(ParticleEmitterDefinition e, Emission? timing) =>
        MotionCard(e) && VariesOverLife(e.Velocity) && timing != null && timing.Lifespan > 0 &&
        timing.Lifespan == timing.MaxLifespan && timing.LifetimeSeconds.Count == 0 &&
        e.DragField == null && e.Drag.Constant == 0 && e.Drag.Keys.Count == 0 &&
        e.BirthDrag.Constant == Vector3.Zero && e.BirthDrag.Keys.Count == 0;

    private static Sprite MapMotion(Sprite sprite, ParticleEmitterDefinition e, Emission timing, float scale)
    {
        if (!MotionCard(e) || sprite.Spawn.Geometry != SpawnGeometry.Box) return sprite;
        var velocity = CanMapVelocity(e, timing);
        var local = VariesOverLife(e.Acceleration) && e.Acceleration.Probabilities.Count == 0;
        var world = VariesOverLife(e.WorldAcceleration) && e.WorldAcceleration.Probabilities.Count == 0;
        if (!local && !world && !velocity) return sprite;
        Vector3 Convert(Vector3 v) => new Vector3(v.X, -v.Z, v.Y) * scale;
        Vector3 Delta(ParticleCurve<Vector3> curve, float t) =>
            Convert(curve.Evaluate(t, Vector3.Lerp) - curve.Evaluate(0, Vector3.Lerp));
        // Spawn already includes v(0). A linear velocity segment needs a
        // constant dv/dt between keys, with a narrow step at each slope change.
        var knots = e.Velocity.Keys.Select(k => k.Time).Where(t => t > 0 && t < 1)
            .Append(0f).Append(1f).Distinct().Order().ToArray();
        var times = new SortedSet<float> { 0, 1 };
        if (local) times.UnionWith(e.Acceleration.Keys.Select(k => k.Time));
        if (world) times.UnionWith(e.WorldAcceleration.Keys.Select(k => k.Time));
        if (velocity)
            for (int i = 1; i < knots.Length - 1; i++)
            {
                times.Add(knots[i]);
                times.Add(knots[i] - Math.Min(.0001f, (knots[i] - knots[i-1]) * .5f));
            }
        var values = times.Where(t => t >= 0 && t <= 1).Select(t =>
        {
            var force = local ? Delta(e.Acceleration, t) : Vector3.Zero;
            if (velocity)
            {
                int i = Math.Clamp(Array.FindLastIndex(knots, x => x <= t), 0, knots.Length - 2);
                var a = knots[i];
                var b = knots[i+1];
                force += (Delta(e.Velocity, b) - Delta(e.Velocity, a)) / ((b-a) * timing.Lifespan);
            }
            return (t, force, world ? Delta(e.WorldAcceleration, t) : Vector3.Zero);
        }).ToArray();
        return sprite with { MotionForces = values };
    }

    private static Sprite Channels(Sprite sprite, ParticleEmitterDefinition e, Emission timing, float scale,
        bool mapRoll, int axis, bool randomTint, bool randomColor)
    {
        var ribbon = Ribbon(e, timing);
        if (ribbon && (e.Trail?.Arbitrary ?? ParticleAudit.SourceType(e) == "ArbitraryTrail"))
        {
            var r = e.BirthRotation.Evaluate(0, Vector3.Lerp) * (MathF.PI / 180);
            var n = Vector3.Transform(Vector3.UnitZ, Quaternion.CreateFromYawPitchRoll(r.Y, r.X, r.Z));
            sprite = sprite with { Normal = new(n.X, -n.Z, n.Y) };
        }
        sprite = sprite with
        {
            Ribbon = ribbon,
            RibbonSmoothing = e.Trail?.Smoothing ?? 0,
            RibbonRepeat = (e.Trail?.Tiling.Evaluate(0, Vector3.Lerp).X ?? 0) * scale,
            RibbonWake = e.Trail?.Wake == true,
            RibbonCutoff = (e.Trail?.Cutoff ?? 0) * scale,
            RibbonPointLimit = e.Trail?.MaxAddedPerFrame ?? 0,
            Endpoint = e.Primitive == ParticlePrimitive.Beam ? 1 : e.Primitive == ParticlePrimitive.Trail && !ribbon ? 0 : null,
            BindStrength = sprite.FollowOrigin ? e.BindWeight.Evaluate(0, float.Lerp) : 1,
            TintRelative = randomTint
        };
        if (randomColor)
        {
            // Both probabilities multiply the original channel. Keep the two
            // curves paired by quantile, and each RGBA channel independent.
            sprite = sprite with
            {
                BirthTint = Enumerable.Range(0, 4).Select(i => Combine(e.BirthColor.Probabilities.ElementAtOrDefault(i),
                    e.Color.Probabilities.ElementAtOrDefault(i), (a,b) => a * b)).ToArray()
            };
        }
        if (mapRoll) sprite = MapRoll(sprite, e, timing, axis);
        sprite = MapMotion(sprite, e, timing, scale);
        // Ring launches have a calibrated scalar damping/lift solution. Ray and
        // anchored trail paths own scratch vector 9 for their second endpoint.
        if (sprite.NativeRing || sprite.Spawn.Geometry == SpawnGeometry.Ring || sprite.Ray != null ||
            sprite.Endpoint != null || sprite.AnchoredTrailLimit > 0) return sprite;
        int[] axes = [0, 2, 1];
        if (e.BirthDrag.Probabilities.Count != 0 || e.Drag.Probabilities.Count != 0)
        {
            var birth = e.BirthDrag.Evaluate(0, Vector3.Lerp);
            var drag = e.Drag.Evaluate(0, float.Lerp);
            var factors = axes.Select((i, j) =>
            {
                var total = sprite.Drag[j];
                var fixedDrag = total - Math.Max(0, birth[i]) - Math.Max(0, drag);
                return Combine(e.BirthDrag.Probabilities.ElementAtOrDefault(i), e.Drag.Probabilities.FirstOrDefault(),
                    (a,b) => total == 0 ? 1 : (fixedDrag + Math.Max(0, birth[i] * a) + Math.Max(0, drag * b)) / total);
            }).ToArray();
            if (factors.Any(d => d.Keys.Any(k => k.Scale != 1))) sprite = sprite with { DragFactors = factors };
        }
        // BasicMovement supplies the nominal acceleration. Apply only each
        // random deviation as a force, with world axes independent of heading.
        Distribution[] Force(ParticleCurve<Vector3> a, ParticleCurve<Vector3>? b = null)
        {
            if (a.Probabilities.Count == 0 && (b == null || b.Probabilities.Count == 0)) return [];
            var first = a.Evaluate(0, Vector3.Lerp);
            var second = b?.Evaluate(0, Vector3.Lerp) ?? Vector3.Zero;
            var delta = axes.Select(i => Combine(a.Probabilities.ElementAtOrDefault(i), b?.Probabilities.ElementAtOrDefault(i),
                (x,y) => (first[i] * (x - 1) + second[i] * (y - 1)) * (i == 2 ? -scale : scale))).ToArray();
            return delta.Any(d => d.Keys.Any(k => k.Scale != 0)) ? delta : [];
        }
        sprite = sprite with
        {
            RandomAcceleration = Force(e.BirthAcceleration, e.Acceleration),
            RandomWorldAcceleration = Force(e.WorldAcceleration)
        };
        return sprite;
    }
}
