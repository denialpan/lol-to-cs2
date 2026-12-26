using System.IO;
using System.Numerics;
using LeagueToolkit.Core.Mesh;

namespace LeagueVfxViewer.Models;

internal readonly record struct MeshCorner(Vector3 Position, Vector2 Uv, Vector4 Color);

internal sealed class ParticleMesh
{
    public const int Resolution = 256;
    public MeshCorner[] Vertices { get; }
    public float Extent { get; }
    public Vector3 Normal { get; } = Vector3.UnitZ;
    public Vector3 Center { get; }
    public bool Oriented { get; }
    public bool CameraFacing { get; }
    public bool Animated { get; }
    public sealed record Map(Vector2[] Uv, Vector4[]? Tint);
    private readonly Lazy<Map> _projection;
    private readonly Func<float, Map> _project;

    public static MeshCorner[]? Read(Stream input)
    {
        var mesh = StaticMesh.ReadBinary(input);
        if (mesh.Faces.Count is 0 or > 4096) return null;
        var points = mesh.Vertices.ToArray();
        var vertices = new MeshCorner[3 * mesh.Faces.Count];
        MeshCorner Corner(int id, Vector2 uv)
        {
            if (!mesh.HasVertexColors) return new(points[id], uv, Vector4.One);
            var c = mesh.VertexColors[id];
            return new(points[id], uv, new(c.R, c.G, c.B, c.A));
        }
        int i = 0;
        foreach (var f in mesh.Faces)
        {
            vertices[i++] = Corner(f.VertexId0, f.UV0);
            vertices[i++] = Corner(f.VertexId1, f.UV1);
            vertices[i++] = Corner(f.VertexId2, f.UV2);
        }
        return vertices.Any(v => !float.IsFinite(v.Position.LengthSquared() + v.Uv.LengthSquared())) ? null : vertices;
    }

    public static ParticleMesh? Fit(MeshCorner[] vertices, ParticleEmitterDefinition e, bool randomYaw)
    {
        var bounds = vertices.Select(v => Vector3.Abs(v.Position)).Aggregate(Vector3.Max);
        var radius = Math.Max(bounds.X, bounds.Z);
        if (radius <= 0) return null;
        if (randomYaw)
        {
            if (Math.Min(bounds.X, bounds.Z) < .8f * radius || bounds.Y > .5f * radius) return null;
            return new(vertices, radius);
        }
        // A detached ground pulse still has a fixed XZ footprint. Its spawn
        // position and velocity supply the independent vertical translation.
        if (e.IsGroundLayer && e.UniformScale && e.BindWeight.Constant == 0 &&
            bounds.Y <= .5f * radius && e.BirthRotationVelocity.Constant == Vector3.Zero)
            return new(vertices, radius);
        // A raised slash or card needs its own plane instead of an XZ footprint.
        if (bounds.Y < .6f * radius || e.BindWeight.Constant != 1 || e.BirthRotationVelocity.Constant != Vector3.Zero ||
            e.BirthScale.Probabilities.Any(p => p.Keys.Count > 1)) return null;
        var projection = new ParticleMesh(vertices, e);
        return projection.Extent > 0 && float.IsFinite(projection.Extent) ? projection : null;
    }

    // Freely tumbling ribbons have no fixed ground plane. Project their
    // front view about the original pivot and retain roll on the sprite.
    internal static ParticleMesh? CameraProjection(MeshCorner[] vertices, ParticleEmitterDefinition e)
    {
        if (e.Primitive != ParticlePrimitive.CameraQuad || e.BirthRotation.Probabilities.Count != 3 ||
            e.BirthScale.Constant.X != e.BirthScale.Constant.Y ||
            e.Scale.Keys.Any(k => k.Value.X != k.Value.Y)) return null;
        for (int axis = 0; axis < 3; axis++)
        {
            var keys = e.BirthRotation.Probabilities[axis].Keys;
            if (keys.Count < 2 || (keys.Max(k => k.Value) - keys.Min(k => k.Value)) *
                Math.Abs(e.BirthRotation.Constant[axis]) < 359.99f) return null;
        }
        var bounds = vertices.Select(v => Vector3.Abs(v.Position)).Aggregate(Vector3.Max);
        var radius = Math.Max(bounds.X, bounds.Y);
        if (radius <= 0 || Math.Min(bounds.X, bounds.Y) < radius * .5f) return null;
        return new(vertices, radius, true);
    }

    private ParticleMesh(MeshCorner[] vertices, float radius, bool cameraFacing = false)
    {
        Vertices = vertices;
        Extent = radius;
        CameraFacing = cameraFacing;
        _project = _ => Project(vertices, v => new Vector2(v.X, cameraFacing ? -v.Y : v.Z) / radius);
        _projection = new(() => _project(0));
    }

    private ParticleMesh(MeshCorner[] vertices, ParticleEmitterDefinition e)
    {
        Vertices = vertices;
        Oriented = true;
        var birth = e.BirthScale.Evaluate(0, Vector3.Lerp);
        var yaw = Quaternion.CreateFromAxisAngle(Vector3.UnitY, e.BirthRotation.Constant.Y * MathF.PI / 180);
        Vector3 Size(float t)
        {
            var size = birth * e.Scale.Evaluate(t, Vector3.Lerp);
            return e.UniformScale ? new Vector3(size.X) : size;
        }
        Vector3 World(Vector3 point, Vector3 size)
        {
            var v = Vector3.Transform(point * size, yaw);
            return new(v.X, -v.Z, v.Y);
        }
        var sizes = e.Scale.Keys.Select(k => Size(k.Time)).Append(Size(0)).Distinct().ToArray();
        Animated = sizes.Length > 1;
        var reference = sizes.MaxBy(v => v.LengthSquared());
        var sum = Vector3.Zero;
        for (int i = 0; i < vertices.Length; i += 3)
        {
            var a = World(vertices[i].Position, reference);
            sum += Vector3.Cross(World(vertices[i+1].Position, reference) - a, World(vertices[i+2].Position, reference) - a);
        }
        if (sum.LengthSquared() > 1e-8f) Normal = Vector3.Normalize(sum);
        var right = Math.Abs(Normal.Z) > .99999f ? Vector3.UnitX : Vector3.Normalize(Vector3.Cross(Vector3.UnitZ, Normal));
        var up = Vector3.Cross(Normal, right);
        var min = new Vector3(float.PositiveInfinity);
        var max = new Vector3(float.NegativeInfinity);
        foreach (var size in sizes)
        foreach (var vertex in vertices)
        {
            var point = World(vertex.Position, size);
            min = Vector3.Min(min, point);
            max = Vector3.Max(max, point);
        }
        Center = (min + max) * .5f;
        Vector2 Plane(Vector3 v) => new(Vector3.Dot(v - Center, right), -Vector3.Dot(v - Center, up));
        var bounds = Vector2.Zero;
        foreach (var size in sizes)
        foreach (var vertex in vertices)
            bounds = Vector2.Max(bounds, Vector2.Abs(Plane(World(vertex.Position, size))));
        Extent = Math.Max(bounds.X, bounds.Y);
        _project = age =>
        {
            var size = Size(age);
            return Project(vertices, v => Plane(World(v, size)) / Extent);
        };
        _projection = new(() => _project(0));
    }

    public Map Projection(float age) => Animated ? _project(age) : _projection.Value;

    private static Map Project(MeshCorner[] vertices, Func<Vector3, Vector2> project)
    {
        const int n = Resolution;
        var uv = new Vector2[n * n];
        var tint = vertices.Any(v => v.Color != Vector4.One) ? new Vector4[n * n] : null;
        Array.Fill(uv, new Vector2(float.NaN));
        Vector2 Pixel(Vector3 v) => Vector2.Clamp(project(v), -Vector2.One, Vector2.One) * (n * .5f) + new Vector2((n - 1) * .5f);
        static float Cross(Vector2 a, Vector2 b) => a.X * b.Y - a.Y * b.X;
        for (int i = 0; i < vertices.Length; i += 3)
        {
            var a = Pixel(vertices[i].Position);
            var b = Pixel(vertices[i + 1].Position);
            var c = Pixel(vertices[i + 2].Position);
            var area = Cross(b - a, c - a);
            if (Math.Abs(area) < 1e-6f) continue;
            var min = Vector2.Min(a, Vector2.Min(b, c));
            var max = Vector2.Max(a, Vector2.Max(b, c));
            for (int y = (int)Math.Ceiling(min.Y); y <= max.Y; y++)
            for (int x = (int)Math.Ceiling(min.X); x <= max.X; x++)
            {
                var d = new Vector2(x, y) - a;
                var u = Cross(d, c - a) / area;
                var v = Cross(b - a, d) / area;
                if (u < -1e-5f || v < -1e-5f || u + v > 1.00001f) continue;
                if (tint != null)
                    tint[y * n + x] = vertices[i].Color * (1 - u - v) + vertices[i + 1].Color * u + vertices[i + 2].Color * v;
                uv[y * n + x] = vertices[i].Uv * (1 - u - v) + vertices[i + 1].Uv * u + vertices[i + 2].Uv * v;
            }
        }
        return new(uv, tint);
    }
}
