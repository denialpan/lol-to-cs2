using System.Numerics;
using LeagueVfxViewer.Models;
using LeagueVfxViewer.Source2;

namespace LeagueVfxViewer.Services;

internal static class SpawnConversion
{
    private readonly record struct Bounds(Vector3 Min, Vector3 Max)
    {
        public Bounds Translate(Vector3 v) => new(Min + v, Max + v);
        public Bounds Transform(Func<Vector3, Vector3> convert)
        {
            var a = convert(Min);
            var b = convert(Max);
            return new(Vector3.Min(a, b), Vector3.Max(a, b));
        }

        // Enclose the swept box for arbitrary launch axes which have no direct sprite initializer.
        public Bounds Rotate(Vector3 axis, float start, float end)
        {
            var min = new Vector3(float.PositiveInfinity);
            var max = new Vector3(float.NegativeInfinity);
            var steps = Math.Clamp((int)MathF.Ceiling(MathF.Abs(end - start) / 15), 1, 24);
            for (int step = 0; step <= steps; step++)
            {
                var rotation = Quaternion.CreateFromAxisAngle(axis, float.Lerp(start, end, (float)step / steps) * (MathF.PI / 180));
                for (int i = 0; i < 8; i++)
                {
                    var corner = new Vector3((i & 1) == 0 ? Min.X : Max.X, (i & 2) == 0 ? Min.Y : Max.Y,
                        (i & 4) == 0 ? Min.Z : Max.Z);
                    var v = Vector3.Transform(corner, rotation);
                    min = Vector3.Min(min, v);
                    max = Vector3.Max(max, v);
                }
            }
            return new(min, max);
        }
    }

    private static (float Min, float Max) Range(float value, IReadOnlyList<ParticleCurve<float>> tables, int channel)
    {
        if (channel >= tables.Count) return (value, value);
        var table = tables[channel];
        if (table.Keys.Count == 0) return (value * table.Constant, value * table.Constant);
        return (table.Keys.Min(k => k.Value * value), table.Keys.Max(k => k.Value * value));
    }

    private static Bounds Components(ParticleCurve<Vector3> curve, float age = 0)
    {
        var v = curve.Evaluate(age, Vector3.Lerp);
        var x = Range(v.X, curve.Probabilities, 0);
        var y = Range(v.Y, curve.Probabilities, 1);
        var z = Range(v.Z, curve.Probabilities, 2);
        return new(new(x.Min, y.Min, z.Min), new(x.Max, y.Max, z.Max));
    }

    // Two independent full turns sweep a local X offset into a spherical
    // shell. Keep velocity coupled to the same direction instead of sampling
    // independent Cartesian bounds for position and velocity.
    private static bool RadialShell(ParticleEmitterDefinition e, Bounds position, Bounds velocity)
    {
        if (e.Shape != ParticleSpawnShape.Point || e.EmitRotations.Length != 2 ||
            position.Min.X < 0 || position.Max.X <= 0 || position.Min.Y != 0 || position.Max.Y != 0 ||
            position.Min.Z != 0 || position.Max.Z != 0 || velocity.Min.X <= 0) return false;

        // A sphere cannot rotate an independent tangential component with
        // the launch. Only approximate near-radial velocities (within 1%).
        var lateral = Vector3.Max(Vector3.Abs(velocity.Min), Vector3.Abs(velocity.Max)) with { X = 0 };
        if (lateral.Length() > velocity.Min.X * .01f) return false;
        foreach (var (axis, angle) in e.EmitRotations)
        {
            var (min, max) = Range(angle.Evaluate(0, float.Lerp), angle.Probabilities, 0);
            if (axis.LengthSquared() < 1e-8f || max - min < 359.99f) return false;
        }
        var first = Vector3.Normalize(e.EmitRotations[0].Axis);
        var second = Vector3.Normalize(e.EmitRotations[1].Axis);
        return Math.Abs(first.X) < .0001f && Math.Abs(Vector3.Dot(first, second)) < .0001f;
    }

    internal static bool VerticalShell(ParticleEmitterDefinition e)
    {
        if (e.Shape != ParticleSpawnShape.Point || e.EmitRotations.Length != 3) return false;
        var offset = Components(e.EmitOffset);
        var speed = Components(e.BirthVelocity);
        if (offset.Min.Y <= 0 || speed.Min.Y <= 0 || offset.Min != Vector3.UnitY * offset.Min.Y ||
            offset.Max != Vector3.UnitY * offset.Max.Y || speed.Min != Vector3.UnitY * speed.Min.Y ||
            speed.Max != Vector3.UnitY * speed.Max.Y) return false;
        // The first rotation about Y leaves the launch unchanged. The next
        // two turns sweep the offset and velocity together over the sphere.
        Vector3[] axes = [Vector3.UnitY, Vector3.UnitZ, Vector3.UnitX];
        for (int i = 0; i < axes.Length; i++)
        {
            var (axis, angle) = e.EmitRotations[i];
            var range = Range(angle.Evaluate(0, float.Lerp), angle.Probabilities, 0);
            if (Vector3.DistanceSquared(Vector3.Abs(axis), axes[i]) > 1e-8f || range.Max - range.Min < 359.99f) return false;
        }
        return true;
    }

    // VerticalShell verifies the Y, Z, X sequence. Convert the signed axes
    // through (x, y, z) -> (x, -z, y), without scaling degrees as distances.
    internal static (Vector3 Min, Vector3 Max) ShellAngles(ParticleEmitterDefinition e)
    {
        var min = Vector3.Zero;
        var max = Vector3.Zero;
        foreach (var (axis, angle) in e.EmitRotations)
        {
            var source = new Vector3(axis.X, -axis.Z, axis.Y);
            int channel = Math.Abs(source.X) > .99f ? 0 : Math.Abs(source.Y) > .99f ? 1 : 2;
            var value = Math.Sign(source[channel]) * angle.Evaluate(0, float.Lerp);
            var range = Range(value, angle.Probabilities, 0);
            min[channel] = range.Min == 0 ? 0 : range.Min;
            max[channel] = range.Max == 0 ? 0 : range.Max;
        }
        return (min, max);
    }

    // A quarter turn on both axes puts the long local X edge along
    // horizontal motion. The emit turn rotates position and velocity together.
    internal static bool RadialGroundCard(ParticleEmitterDefinition e)
    {
        if (e.Primitive != ParticlePrimitive.ArbitraryQuad || !e.DirectionOriented || e.GroundPlane ||
            e.Shape != ParticleSpawnShape.Point || e.EmitRotations.Length != 1 ||
            ParticleExport.FixedBirthAngles(e) != new Vector3(90, 90, 0) ||
            e.BirthRotation.Probabilities.Any(p => p.Keys.Count > 0) ||
            e.BirthRotationVelocity.Constant != Vector3.Zero || e.Rotation.Constant != Vector3.Zero ||
            e.Rotation.Keys.Count != 0 || e.Position.Constant != Vector3.Zero || e.Position.Keys.Count != 0 ||
            e.Velocity.Constant != Vector3.Zero || e.Velocity.Keys.Count != 0) return false;
        var (axis, angle) = e.EmitRotations[0];
        var turn = Range(angle.Evaluate(0, float.Lerp), angle.Probabilities, 0);
        var offset = Components(e.EmitOffset);
        var velocity = Components(e.BirthVelocity);
        return Math.Abs(Vector3.Normalize(axis).Y) > .9999f && turn.Max - turn.Min >= 359.99f &&
            offset.Min == offset.Max && offset.Min is { X: > 0, Y: 0 } &&
            velocity.Min is { X: > 0, Y: 0, Z: 0 } && velocity.Max is { Y: 0, Z: 0 };
    }

    // A radial card can carry its sideways displacement in the transparent
    // margin. This avoids turning a fixed side offset into extra travel.
    internal static float CardSideOffset(ParticleEmitterDefinition e)
    {
        if (!RadialGroundCard(e) || e.Texture == null || e.UniformScale ||
            e.Scale.Keys.Count != 0 || e.Scale.Constant != Vector3.One || e.BirthScale.Keys.Count != 0) return 0;
        var side = Components(e.EmitOffset).Min.Z;
        var size = e.BirthScale.Constant * ParticleSheet.Envelope(e);
        return Math.Abs(side) + Math.Abs(size.Y) <= Math.Abs(size.X) ? side : 0;
    }

    public static SpawnDistribution Convert(ParticleEmitterDefinition e, float scale, float birthAge = 0)
    {
        Vector3 ZUp(Vector3 v) => new Vector3(v.X, -v.Z, v.Y) * scale;
        var position = Components(e.EmitOffset);
        var velocity = Components(e.BirthVelocity, birthAge);
        if (RadialGroundCard(e))
        {
            var distance = (CardSideOffset(e) != 0 ? position.Min.X : position.Min.Length()) * scale;
            return new(SpawnGeometry.Ring, Vector3.Zero, Vector3.Zero, Vector3.Zero, Vector3.Zero,
                distance, distance, velocity.Min.X * scale, velocity.Max.X * scale);
        }
        // A vertical offset and launch tilted together, then spun around Y,
        // share one direction. A box would break that correlation.
        if (e.Shape == ParticleSpawnShape.Point && e.EmitRotations.Length == 2 &&
            position.Min == position.Max && position.Min == Vector3.UnitY * position.Min.Y && position.Min.Y > 0 &&
            velocity.Min == Vector3.UnitY * velocity.Min.Y && velocity.Max == Vector3.UnitY * velocity.Max.Y &&
            velocity.Min.Y >= 0 && e.Position.Evaluate(0, Vector3.Lerp) == Vector3.Zero &&
            e.Velocity.Evaluate(0, Vector3.Lerp) == Vector3.Zero)
        {
            var (tiltAxis, tilt) = e.EmitRotations[0];
            var (yawAxis, yaw) = e.EmitRotations[1];
            var pitch = Range(tilt.Evaluate(0, float.Lerp), tilt.Probabilities, 0);
            var spin = Range(yaw.Evaluate(0, float.Lerp), yaw.Probabilities, 0);
            if (Math.Abs(Vector3.Normalize(tiltAxis).Y) < .0001f && Math.Abs(Vector3.Normalize(yawAxis).Y) > .9999f &&
                pitch.Min == 0 && pitch.Max is > 0 and <= 90 && spin.Max - spin.Min >= 359.99f)
                return new(SpawnGeometry.Cone, Vector3.Zero, Vector3.Zero, Vector3.Zero, Vector3.Zero,
                    position.Min.Y * scale, position.Max.Y * scale, velocity.Min.Y * scale, velocity.Max.Y * scale)
                    { ConeAngle = pitch.Max };
        }
        // Two full turns of a stationary ray rotate its offset without
        // changing the distance from the emitter. A box loses that radius.
        if (e.Primitive == ParticlePrimitive.Ray && e.Shape == ParticleSpawnShape.Point &&
            position.Min == position.Max && position.Min != Vector3.Zero && velocity.Min == Vector3.Zero &&
            velocity.Max == Vector3.Zero && e.EmitRotations.Length == 2 &&
            Math.Abs(Vector3.Dot(Vector3.Normalize(e.EmitRotations[0].Axis), Vector3.Normalize(e.EmitRotations[1].Axis))) < .0001f &&
            e.EmitRotations.All(r =>
            {
                var range = Range(r.Angle.Evaluate(0, float.Lerp), r.Angle.Probabilities, 0);
                return range.Max - range.Min >= 359.99f;
            }))
        {
            var center = ZUp(e.Position.Evaluate(0, Vector3.Lerp));
            var drift = ZUp(e.Velocity.Evaluate(0, Vector3.Lerp));
            var distance = position.Min.Length() * scale;
            return new(SpawnGeometry.Sphere, center, center, drift, drift, distance, distance, 0, 0);
        }
        var vertical = VerticalShell(e);
        if (vertical || RadialShell(e, position, velocity))
        {
            var center = ZUp(e.Position.Evaluate(0, Vector3.Lerp));
            var drift = ZUp(e.Velocity.Evaluate(0, Vector3.Lerp));
            return new(SpawnGeometry.Sphere, center, center, drift, drift,
                position.Min[vertical ? 1 : 0] * scale, position.Max[vertical ? 1 : 0] * scale,
                velocity.Min[vertical ? 1 : 0] * scale, velocity.Max[vertical ? 1 : 0] * scale);
        }
        var geometry = e.Shape switch
        {
            ParticleSpawnShape.Ring => SpawnGeometry.Ring,
            ParticleSpawnShape.Sphere => SpawnGeometry.Sphere,
            _ => SpawnGeometry.Box
        };
        if (e.Shape == ParticleSpawnShape.Box)
        {
            var half = Vector3.Abs(e.ShapeExtents);
            position = new(position.Min - half, position.Max + half);
        }
        foreach (var (axis, angle) in e.EmitRotations)
        {
            if (axis.LengthSquared() < 1e-8f) continue;
            var direction = Vector3.Normalize(axis);
            var (min, max) = Range(angle.Evaluate(0, float.Lerp), angle.Probabilities, 0);
            if (e.Shape == ParticleSpawnShape.Point && MathF.Abs(direction.Y) > 0.9999f &&
                max - min >= 359.99f && position.Min == position.Max && position.Min.X == 0 && position.Min.Z == 0)
            {
                geometry = SpawnGeometry.Ring;
                continue;
            }
            position = position.Rotate(direction, min, max);
            velocity = velocity.Rotate(direction, min, max);
        }

        var speedMin = 0f;
        var speedMax = 0f;
        var radius = Math.Abs(e.ShapeRadius);
        if (geometry != SpawnGeometry.Box)
        {
            // League launches along local X before turning each particle around the emitter.
            speedMin = velocity.Min.X;
            speedMax = velocity.Max.X;
            if (geometry == SpawnGeometry.Ring)
            {
                var lateral = Math.Max(Math.Abs(velocity.Min.Z), Math.Abs(velocity.Max.Z));
                velocity = new(new(-lateral, velocity.Min.Y, -lateral), new(lateral, velocity.Max.Y, lateral));
                position = new(position.Min + Vector3.UnitY * Math.Min(0, e.ShapeHeight),
                    position.Max + Vector3.UnitY * Math.Max(0, e.ShapeHeight));
            }
            else
            {
                velocity = new(velocity.Min with { X = 0 }, velocity.Max with { X = 0 });
            }
        }
        position = position.Translate(e.Position.Evaluate(0, Vector3.Lerp)).Transform(ZUp);
        velocity = velocity.Translate(e.Velocity.Evaluate(0, Vector3.Lerp)).Transform(ZUp);
        return new(geometry, position.Min, position.Max, velocity.Min, velocity.Max,
            e.FillShape ? 0 : radius * scale, radius * scale, speedMin * scale, speedMax * scale);
    }
}
