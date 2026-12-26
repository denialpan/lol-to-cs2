using System.Numerics;

namespace LeagueVfxViewer.Models;

public abstract record AssetPreviewData(string AssetPath, AssetKind Kind);

public sealed record TexturePreviewData(
    string AssetPath,
    int Width,
    int Height,
    int MipCount,
    byte[] BgraPixels)
    : AssetPreviewData(AssetPath, AssetKind.Texture);

public sealed record MeshPreviewData(
    string AssetPath,
    int VertexCount,
    int IndexCount,
    int RangeCount,
    Vector3 BoundsMin,
    Vector3 BoundsMax,
    Vector3[] Positions,
    int[] Indices,
    IReadOnlyList<string> Materials)
    : AssetPreviewData(AssetPath, AssetKind.SkinnedMesh)
{
    public int TriangleCount => IndexCount / 3;
}

public sealed record SkeletonPreviewData(
    string AssetPath,
    string Name,
    string AssetName,
    int JointCount,
    int InfluenceCount,
    IReadOnlyList<SkeletonJointPreview> Roots)
    : AssetPreviewData(AssetPath, AssetKind.Skeleton);

public sealed class SkeletonJointPreview
{
    public required string Name { get; init; }
    public required short Id { get; init; }
    public required short ParentId { get; init; }
    public required float Radius { get; init; }
    public required Vector3 Translation { get; init; }
    public List<SkeletonJointPreview> Children { get; } = [];
    public string DisplayName => $"{Name}  [{Id}]";
    public string Details => $"Parent {ParentId}  •  Position {Translation.X:0.##}, {Translation.Y:0.##}, {Translation.Z:0.##}  •  Radius {Radius:0.##}";
}

public sealed record AnimationPreviewData(
    string AssetPath,
    string Encoding,
    float Duration,
    float Fps,
    int EstimatedFrames,
    int AnimatedJointCount,
    string Flags,
    AnimatedMeshPreviewData? AnimatedMesh = null)
    : AssetPreviewData(AssetPath, AssetKind.Animation);

public readonly record struct JointPose(Quaternion Rotation, Vector3 Translation, Vector3 Scale);

public sealed record AnimatedMeshPreviewData(
    string MeshPath,
    string SkeletonPath,
    Vector3 BoundsMin,
    Vector3 BoundsMax,
    Vector3[] BindPositions,
    Vector3[] BindNormals,
    Vector4[] BlendWeights,
    Vector4[] BlendJoints,
    int[] Indices,
    JointPose?[][] LocalFrames,
    int[] Parents,
    int[] JointOrder,
    Matrix4x4[] RestLocal,
    Matrix4x4[] InverseBind,
    IReadOnlyList<string> JointNames,
    float SampleFps,
    float Duration,
    IReadOnlyList<ParticleSystemDefinition> ParticleSystems)
{
    public int FrameCount => Math.Max(1, (int)MathF.Ceiling(Duration * SampleFps - 0.0001f));

    public void SamplePose(float seconds, Matrix4x4[] world, Matrix4x4[] skinning)
    {
        var intervals = LocalFrames.Length - 1;
        var frame = Math.Clamp(seconds * SampleFps * intervals / FrameCount, 0, intervals);
        var first = Math.Min((int)frame, intervals - 1);
        var amount = frame - first;
        if (first == intervals - 1)
        {
            var start = first * (float)FrameCount / intervals / SampleFps;
            if (Duration > start) amount = Math.Clamp((seconds - start) / (Duration - start), 0, 1);
        }
        foreach (var i in JointOrder)
        {
            var local = RestLocal[i];
            if (LocalFrames[first][i] is { } a)
            {
                var b = LocalFrames[first + 1][i] ?? a;
                local = Matrix4x4.CreateScale(Vector3.Lerp(a.Scale, b.Scale, amount))
                    * Matrix4x4.CreateFromQuaternion(Quaternion.Slerp(a.Rotation, b.Rotation, amount))
                    * Matrix4x4.CreateTranslation(Vector3.Lerp(a.Translation, b.Translation, amount));
            }
            world[i] = Parents[i] < 0 ? local : local * world[Parents[i]];
            skinning[i] = InverseBind[i] * world[i];
        }
    }
    public Vector2[] Uvs { get; init; } = [];
    public IReadOnlyList<MeshSurface> Surfaces { get; init; } = [];
}

public sealed record MeshSurface(int Start, int Count, ParticleTextureData? Texture);

public sealed record BinPreviewData(
    string AssetPath,
    bool IsOverride,
    int DependencyCount,
    IReadOnlyList<string> Dependencies,
    IReadOnlyList<BinObjectPreview> Objects,
    IReadOnlyList<ParticleSystemDefinition> ParticleSystems)
    : AssetPreviewData(AssetPath, AssetKind.PropertyBin);

public sealed record BinObjectPreview(
    uint PathHash,
    uint ClassHash,
    IReadOnlyList<BinPropertyPreview> Properties)
{
    public string PathDisplay => $"0x{PathHash:x8}";
    public string ClassDisplay => $"0x{ClassHash:x8}";
    public string PropertyCountDisplay => $"{Properties.Count:N0}";
}

public sealed record BinPropertyPreview(uint NameHash, string Type, string Value)
{
    public string NameDisplay => $"0x{NameHash:x8}";
}

public sealed record PreviewErrorData(string AssetPath, AssetKind FailedKind, string Message)
    : AssetPreviewData(AssetPath, FailedKind);
