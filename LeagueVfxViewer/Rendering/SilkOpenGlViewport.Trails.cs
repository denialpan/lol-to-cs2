using System.Numerics;
using LeagueVfxViewer.Models;

namespace LeagueVfxViewer.Rendering;

public sealed unsafe partial class SilkOpenGlViewport
{
    private static ParticleQuadVertex[] BuildTrailVertices(ParticleRenderBatch batch, Vector3 cameraForward)
    {
        int count = batch.Particles.Count;
        if (count < 2) return [];
        var settings = batch.Emitter.Trail;
        // Source 2's world Z corresponds to Y in this viewport.
        var facing = settings?.WorldAligned == true ? Vector3.UnitY : cameraForward;
        var smooth = settings?.Smoothing is 1 or 2;
        var reverse = settings?.Smoothing == 2;
        ParticleRenderParticle Point(int i) => batch.Particles[reverse ? i : count - 1 - i];

        // The client controls the averaging window globally. Use one neighbor
        // on each side and keep both endpoints attached to their original points.
        var positions = new Vector3[count];
        for (int i = 0; i < count; i++)
            positions[i] = smooth && i > 0 && i < count - 1
                ? (Point(i - 1).Position + Point(i).Position + Point(i + 1).Position) / 3
                : Point(i).Position;

        var pairs = new ParticleQuadVertex[count * 2];
        float distance = 0, widthLimit = float.PositiveInfinity;
        var previousSide = Vector3.Zero;
        int used = 0;
        for (int i = 0; i < count; i++)
        {
            var p = Point(i);
            var center = positions[i];
            var incoming = i == 0 ? Vector3.Zero : center - positions[i - 1];
            var outgoing = i + 1 == count ? Vector3.Zero : positions[i + 1] - center;
            float length = incoming.Length();
            distance += length;
            if (settings is { Cutoff: > 0 } && distance > settings.Cutoff) break;

            float width = Math.Abs(p.Size.X);
            if (settings?.ExportTurnNarrowing == true && i > 0 && i + 1 < count)
            {
                // Approximate the exporter's CP0 heading change before joint smoothing.
                var entering = UnitOrZero(Point(i).Position - Point(i - 1).Position);
                var leaving = UnitOrZero(Point(i + 1).Position - Point(i).Position);
                var bend = Vector3.Distance(entering, leaving);
                width *= 1 - .35f * Math.Clamp((bend - 1) / (MathF.Sqrt(2) - 1), 0, 1);
            }
            else if (settings?.ExportTurnNarrowing == null && reverse && length > 1e-5f)
            {
                // Approximate mode 2's corner threshold by a 60 degree bend.
                float dot = outgoing.LengthSquared() > 1e-10f
                    ? Vector3.Dot(incoming / length, Vector3.Normalize(outgoing)) : 1;
                widthLimit = Math.Min(2 * width, widthLimit + length * .5f);
                if (dot < .5f)
                    widthLimit = Math.Max(0, Math.Min(widthLimit, width) - length * (.5f - dot) / 3);
                width = Math.Min(width, widthLimit);
            }

            Vector3 side;
            if (settings?.Arbitrary == true)
                side = Vector3.Transform(Vector3.UnitX, p.Orientation);
            else
            {
                var a = UnitOrZero(Vector3.Cross(facing, incoming));
                var b = UnitOrZero(Vector3.Cross(facing, outgoing));
                side = smooth ? UnitOrZero(a + b) : a;
                if (side == Vector3.Zero) side = a != Vector3.Zero ? a : b;
                if (side == Vector3.Zero) side = previousSide;
                if (side == Vector3.Zero) side = Vector3.Transform(Vector3.UnitX, p.Orientation);
                previousSide = side;
            }

            var tile = p.TrailTiling;
            float u = settings == null ? (float)i / (count - 1) :
                tile.X > 0 ? (settings.Wake ? p.TrailDistance : distance) / tile.X : 0;
            float span = tile.Y > 0 ? width / tile.Y : tile.Y < 0 ? -tile.Y : 1;
            var offset = side * width;
            pairs[used++] = new(center - offset, Vector2.Zero, p.Color, new(u, .5f - span * .5f));
            pairs[used++] = new(center + offset, Vector2.Zero, p.Color, new(u, .5f + span * .5f));
        }
        if (used < 4) return [];
        // Evaluate material inputs once per point before joining the two edges.
        if (used != pairs.Length) Array.Resize(ref pairs, used);
        ApplyMaterial(batch, pairs, trailPairs: true);
        var vertices = new ParticleQuadVertex[(used - 2) * 3];
        for (int i = 0, j = 0; i < used - 2; i += 2)
        {
            vertices[j++] = pairs[i];
            vertices[j++] = pairs[i + 1];
            vertices[j++] = pairs[i + 3];
            vertices[j++] = pairs[i];
            vertices[j++] = pairs[i + 3];
            vertices[j++] = pairs[i + 2];
        }
        return vertices;

        static Vector3 UnitOrZero(Vector3 v) => v.LengthSquared() > 1e-10f ? Vector3.Normalize(v) : Vector3.Zero;
    }
}
