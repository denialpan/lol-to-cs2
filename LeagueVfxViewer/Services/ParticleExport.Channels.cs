using System.Numerics;
using LeagueVfxViewer.Models;
using LeagueVfxViewer.Source2;

namespace LeagueVfxViewer.Services;

public sealed partial class ParticleExport
{
    private static Distribution[] TurnChannels(Distribution[] values, bool signed) =>
        values.Length == 0 ? [] : [signed ? new(values[1].Keys.Select(k => (k.Time, -k.Scale)).ToArray()) : values[1],
            values[0], values[2]];

    private static Distribution Samples(ParticleCurve<float>? table, Func<float, float> convert)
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

    private static Sprite Channels(Sprite sprite, ParticleEmitterDefinition e, Emission timing, float scale,
        bool mapRoll, int axis, bool randomTint, bool randomColor)
    {
        var ribbon = Ribbon(e, timing);
        if (ribbon && ParticleAudit.SourceType(e) == "ArbitraryTrail")
        {
            var r = e.BirthRotation.Evaluate(0, Vector3.Lerp) * (MathF.PI / 180);
            var n = Vector3.Transform(Vector3.UnitZ, Quaternion.CreateFromYawPitchRoll(r.Y, r.X, r.Z));
            sprite = sprite with { Normal = new(n.X, -n.Z, n.Y) };
        }
        sprite = sprite with
        {
            Ribbon = ribbon,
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
        if (mapRoll)
        {
            const float radians = MathF.PI / 180;
            var start = e.Rotation.Evaluate(0, Vector3.Lerp)[axis];
            var roll = e.BirthRotation.Evaluate(0, Vector3.Lerp)[axis];
            var spin = e.BirthRotationVelocity.Evaluate(0, Vector3.Lerp)[axis];
            var rotation = e.BirthRotation.Probabilities.ElementAtOrDefault(axis);
            var speed = e.BirthRotationVelocity.Probabilities.ElementAtOrDefault(axis);
            var animated = e.Rotation.Keys.Any(k => k.Value[axis] != start);
            var integrate = animated && sprite.SpinDegrees.Min == sprite.SpinDegrees.Max;
            sprite = sprite with
            {
                RollDistribution = rotation != null && (rotation.Keys.Count > 2 || start != 0)
                    ? Samples(rotation, v => (roll * v + start) * radians).Keys : [],
                SpinDistribution = !integrate && speed is { Keys.Count: > 2 }
                    ? Samples(speed, v => spin * v * radians).Keys : [],
                RollKeys = integrate ? e.Rotation.Keys.Select(k => k.Time).Where(t => t > 0 && t < 1)
                    .Append(0f).Append(1f).Distinct().Order().Select(t => (t,
                        (e.Rotation.Evaluate(t, Vector3.Lerp)[axis] - start + sprite.SpinDegrees.Min * t *
                            (timing.Lifespan + timing.MaxLifespan) * .5f) * radians)).ToArray() : [],
                SpinDegrees = integrate ? default : sprite.SpinDegrees
            };
        }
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
