using System.Globalization;
using System.IO;
using System.IO.Hashing;
using System.Numerics;
using System.Reflection;
using System.Text;
using LeagueToolkit.Core.Animation;
using LeagueToolkit.Core.Memory;
using LeagueToolkit.Core.Mesh;
using LeagueToolkit.Core.Meta;
using LeagueToolkit.Core.Meta.Properties;
using LeagueToolkit.Core.Renderer;
using LeagueToolkit.Core.Wad;
using LeagueToolkit.Hashing;
using LeagueVfxViewer.Models;

namespace LeagueVfxViewer.Services;

public sealed partial class AssetPreviewService
{
    private readonly WadHashResolver? _hashResolver;

    public AssetPreviewService(WadHashResolver? hashResolver = null)
    {
        _hashResolver = hashResolver;
    }

    public AssetPreviewData Load(string archivePath, ChunkInfo chunk, CancellationToken cancellationToken)
    {
        try
        {
            using var wad = new WadFile(archivePath);
            if (!wad.Chunks.TryGetValue(chunk.PathHash, out var wadChunk))
            {
                throw new InvalidOperationException("The selected chunk is no longer present in the archive.");
            }

            using var source = wad.OpenChunk(wadChunk);
            using var data = new MemoryStream(Math.Max(0, wadChunk.UncompressedSize));
            source.CopyTo(data);
            cancellationToken.ThrowIfCancellationRequested();
            data.Position = 0;

            return chunk.Kind switch
            {
                AssetKind.Texture => LoadTexture(chunk.PathDisplay, data, cancellationToken),
                AssetKind.SkinnedMesh => LoadMesh(chunk.PathDisplay, data, cancellationToken),
                AssetKind.Skeleton => LoadSkeleton(chunk.PathDisplay, data),
                AssetKind.Animation => LoadAnimation(chunk.PathDisplay, archivePath, data, wad, _hashResolver, cancellationToken),
                AssetKind.PropertyBin => LoadBin(chunk.PathDisplay, archivePath, data, wad, cancellationToken),
                _ => new PreviewErrorData(chunk.PathDisplay, chunk.Kind, "No typed preview is available for this asset.")
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception exception)
        {
            return new PreviewErrorData(chunk.PathDisplay, chunk.Kind, exception.Message);
        }
    }

    private static TexturePreviewData LoadTexture(
        string path,
        Stream data,
        CancellationToken cancellationToken)
    {
        var texture = Texture.Load(data);
        if (texture.Mips.Length == 0)
        {
            throw new InvalidDataException("The texture contains no mip levels.");
        }

        var mip = texture.Mips.OrderByDescending(item => item.Width * item.Height).First();
        var pixels = new byte[checked(mip.Width * mip.Height * 4)];
        var destination = 0;
        for (var y = 0; y < mip.Height; y++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            for (var x = 0; x < mip.Width; x++)
            {
                var color = mip.Span[y, x];
                pixels[destination++] = color.b;
                pixels[destination++] = color.g;
                pixels[destination++] = color.r;
                pixels[destination++] = color.a;
            }
        }

        return new TexturePreviewData(path, mip.Width, mip.Height, texture.Mips.Length, pixels);
    }

    private static MeshPreviewData LoadMesh(
        string path,
        Stream data,
        CancellationToken cancellationToken)
    {
        using var mesh = SkinnedMesh.ReadFromSimpleSkin(data, leaveOpen: true);
        var sourcePositions = mesh.VerticesView.GetAccessor(ElementName.Position).AsVector3Array();
        var positions = new Vector3[sourcePositions.Count];
        for (var index = 0; index < positions.Length; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            positions[index] = sourcePositions[index];
        }

        var indices = new int[mesh.Indices.Count];
        for (var index = 0; index < indices.Length; index++)
        {
            indices[index] = checked((int)mesh.Indices[index]);
        }

        var materials = mesh.Ranges
            .Select(range => string.IsNullOrWhiteSpace(range.Material) ? "(unnamed)" : range.Material)
            .ToArray();

        return new MeshPreviewData(
            path,
            mesh.VerticesView.VertexCount,
            mesh.Indices.Count,
            mesh.Ranges.Count,
            mesh.AABB.Min,
            mesh.AABB.Max,
            positions,
            indices,
            materials);
    }

    private static SkeletonPreviewData LoadSkeleton(string path, Stream data)
    {
        var rig = new RigResource(data);
        var joints = rig.Joints.ToDictionary(
            joint => joint.Id,
            joint => new SkeletonJointPreview
            {
                Name = string.IsNullOrWhiteSpace(joint.Name) ? $"Joint {joint.Id}" : joint.Name,
                Id = joint.Id,
                ParentId = joint.ParentId,
                Radius = joint.Radius,
                Translation = joint.LocalTranslation
            });

        var roots = new List<SkeletonJointPreview>();
        foreach (var joint in joints.Values.OrderBy(joint => joint.Id))
        {
            if (joint.ParentId >= 0 && joints.TryGetValue(joint.ParentId, out var parent))
            {
                parent.Children.Add(joint);
            }
            else
            {
                roots.Add(joint);
            }
        }

        return new SkeletonPreviewData(
            path,
            rig.Name,
            rig.AssetName,
            rig.Joints.Count,
            rig.Influences.Count,
            roots);
    }

    private static AnimationPreviewData LoadAnimation(
        string path,
        string archivePath,
        Stream data,
        WadFile wad,
        WadHashResolver? hashResolver,
        CancellationToken cancellationToken)
    {
        IAnimationAsset animation;
        string encoding;
        string flags;

        try
        {
            var compressed = new CompressedAnimationAsset(data);
            animation = compressed;
            encoding = "Compressed";
            flags = compressed.Flags.ToString();
        }
        catch
        {
            data.Position = 0;
            animation = new UncompressedAnimationAsset(data);
            encoding = "Uncompressed";
            flags = "—";
        }

        using ((IDisposable)animation)
        {
            var pose = new Dictionary<uint, (Quaternion, Vector3, Vector3)>();
            try
            {
                animation.Evaluate(0, pose);
            }
            catch
            {
                // Duration and FPS remain useful for animation variants that cannot be evaluated alone.
            }

            var animatedMesh = TryLoadAnimatedMesh(path, archivePath, wad, hashResolver, animation, cancellationToken);
            return new AnimationPreviewData(
                path,
                encoding,
                animation.Duration,
                animation.Fps,
                Math.Max(1, (int)MathF.Round(animation.Duration * animation.Fps)),
                pose.Count,
                flags,
                animatedMesh);
        }
    }

    private static AnimatedMeshPreviewData? TryLoadAnimatedMesh(
        string animationPath,
        string archivePath,
        WadFile wad,
        WadHashResolver? hashResolver,
        IAnimationAsset animation,
        CancellationToken cancellationToken)
    {
        if (!TryGetCharacterAssetCandidates(animationPath, out var meshCandidates, out var skeletonCandidates)) return null;
        var animationPose = new Dictionary<uint, (Quaternion, Vector3, Vector3)>();
        try { animation.Evaluate(0, animationPose); }
        catch { /* Path matching remains available for clips the toolkit cannot evaluate. */ }
        var animationJointHashes = animationPose.Keys.ToHashSet();

        var hasSkeleton = TryOpenFirstChunk(wad, skeletonCandidates, out var skeletonPath, out var skeletonData);
        if (!hasSkeleton && hashResolver is not null)
            hasSkeleton = TryOpenBestCompanion(
                wad, animationPath, AssetKind.Skeleton, hashResolver, animationJointHashes, null,
                out skeletonPath, out skeletonData);

        var hasMesh = TryOpenFirstChunk(wad, meshCandidates, out var meshPath, out var meshData);
        if (!hasMesh && hashResolver is not null)
            hasMesh = TryOpenBestCompanion(
                wad, animationPath, AssetKind.SkinnedMesh, hashResolver, null,
                hasSkeleton ? skeletonPath : null, out meshPath, out meshData);
        if (!hasMesh || !hasSkeleton)
        {
            meshData?.Dispose();
            skeletonData?.Dispose();
            return null;
        }

        using (meshData)
        using (skeletonData)
        using (var mesh = SkinnedMesh.ReadFromSimpleSkin(meshData, leaveOpen: true))
        {
            var rig = new RigResource(skeletonData);
            var positionsSource = mesh.VerticesView.GetAccessor(ElementName.Position).AsVector3Array();
            var normalsSource = mesh.VerticesView.GetAccessor(ElementName.Normal).AsVector3Array();
            var weightsSource = mesh.VerticesView.GetAccessor(ElementName.BlendWeight).AsVector4Array();
            var indicesSource = mesh.VerticesView.GetAccessor(ElementName.BlendIndex).AsXyzwU8Array();
            var vertexCount = mesh.VerticesView.VertexCount;
            var positions = new Vector3[vertexCount];
            var normals = new Vector3[vertexCount];
            var weights = new Vector4[vertexCount];
            var blendJoints = new Vector4[vertexCount];
            var jointById = rig.Joints.Select((joint, index) => (joint.Id, index)).ToDictionary(item => item.Id, item => item.index);

            int ResolveInfluence(byte influenceIndex)
            {
                // Preserve missing influences so the viewport skips their weights.
                if (influenceIndex >= rig.Influences.Count) return -1;
                return jointById.GetValueOrDefault(rig.Influences[influenceIndex], -1);
            }

            for (var index = 0; index < vertexCount; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                positions[index] = positionsSource[index];
                normals[index] = normalsSource[index];
                weights[index] = weightsSource[index];
                var blend = indicesSource[index];
                blendJoints[index] = new Vector4(
                    ResolveInfluence(blend.Item1), ResolveInfluence(blend.Item2),
                    ResolveInfluence(blend.Item3), ResolveInfluence(blend.Item4));
            }

            var meshIndices = new int[mesh.Indices.Count];
            for (var index = 0; index < meshIndices.Length; index++) meshIndices[index] = checked((int)mesh.Indices[index]);

            var sampleFps = Math.Max(1, animation.Fps);
            var frameCount = Math.Max(1, (int)MathF.Ceiling(animation.Duration * sampleFps - 0.0001f));
            // Keep a bounded cache spanning the whole clip, including the interpolation endpoint.
            var intervals = Math.Min(frameCount, 599);
            var frames = new JointPose?[intervals + 1][];
            var hashes = rig.Joints.Select(j => Elf.HashLower(j.Name)).ToArray();
            var parents = rig.Joints.Select(j => jointById.GetValueOrDefault(j.ParentId, -1)).ToArray();
            var order = new List<int>();
            var visited = new byte[parents.Length];
            void Visit(int i)
            {
                if (visited[i] == 2) return;
                if (visited[i] == 1) throw new InvalidDataException("Cyclic skeleton hierarchy.");
                visited[i] = 1;
                if (parents[i] >= 0) Visit(parents[i]);
                visited[i] = 2;
                order.Add(i);
            }
            for (int i = 0; i < parents.Length; i++) Visit(i);
            var pose = new Dictionary<uint, (Quaternion Rotation, Vector3 Translation, Vector3 Scale)>();
            for (var frame = 0; frame <= intervals; frame++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                pose.Clear();
                var time = frame == intervals ? animation.Duration : frame * (float)frameCount / intervals / sampleFps;
                animation.Evaluate(time, pose);
                frames[frame] = new JointPose?[hashes.Length];
                for (int i = 0; i < hashes.Length; i++)
                    if (pose.TryGetValue(hashes[i], out var t))
                        frames[frame][i] = new JointPose(t.Rotation, t.Translation, t.Scale);
            }

            var uvSource = mesh.VerticesView.GetAccessor(ElementName.Texcoord0).AsVector2Array();
            var uvs = new Vector2[vertexCount];
            for (int i = 0; i < vertexCount; i++) uvs[i] = uvSource[i];
            var names = rig.Joints.Select(joint => joint.Name).ToArray();
            var appearance = LoadAppearance(wad, animationPath, names, cancellationToken);
            return new AnimatedMeshPreviewData(
                meshPath, skeletonPath, mesh.AABB.Min, mesh.AABB.Max,
                positions, normals, weights, blendJoints, meshIndices,
                frames, parents, order.ToArray(), rig.Joints.Select(j => j.LocalTransform).ToArray(),
                rig.Joints.Select(j => j.InverseBindTransform).ToArray(), names, sampleFps, animation.Duration, appearance.Systems)
            {
                Uvs = uvs,
                Surfaces = mesh.Ranges.Select(r => new MeshSurface((int)r.StartIndex, (int)r.IndexCount,
                    appearance.Textures.GetValueOrDefault(r.Material ?? "") ?? appearance.Textures.GetValueOrDefault(""))).ToArray()
            };
        }
    }

    private static IEnumerable<string> GetSkinBinCandidates(string animationPath)
    {
        var normalized = animationPath.Replace('\\', '/').ToLowerInvariant();
        var marker = normalized.IndexOf("assets/characters/", StringComparison.Ordinal);
        if (marker < 0) yield break;
        var characterStart = marker + "assets/characters/".Length;
        var characterEnd = normalized.IndexOf('/', characterStart);
        var skinsMarker = normalized.IndexOf("/skins/", characterEnd, StringComparison.Ordinal);
        if (characterEnd < 0 || skinsMarker < 0) yield break;
        var character = normalized[characterStart..characterEnd];
        var skinStart = skinsMarker + "/skins/".Length;
        var skinEnd = normalized.IndexOf('/', skinStart);
        if (skinEnd < 0) yield break;
        var skin = normalized[skinStart..skinEnd];
        var dataRoot = $"data/characters/{character}/skins/";
        if (skin == "base")
        {
            yield return dataRoot + "skin0.bin";
            yield break;
        }
        yield return dataRoot + skin + ".bin";
        if (skin.StartsWith("skin0", StringComparison.Ordinal) && int.TryParse(skin[4..], out var number))
            yield return dataRoot + $"skin{number}.bin";
    }



    private static bool TryGetCharacterAssetCandidates(
        string animationPath,
        out string[] meshCandidates,
        out string[] skeletonCandidates)
    {
        meshCandidates = [];
        skeletonCandidates = [];
        var normalized = animationPath.Replace('\\', '/').ToLowerInvariant();
        var animationMarker = normalized.IndexOf("/animations/", StringComparison.Ordinal);
        var characterMarker = normalized.IndexOf("assets/characters/", StringComparison.Ordinal);
        if (animationMarker < 0 || characterMarker < 0) return false;
        var root = normalized[..animationMarker];
        var characterStart = characterMarker + "assets/characters/".Length;
        var characterEnd = normalized.IndexOf('/', characterStart);
        if (characterEnd < 0) return false;
        var character = normalized[characterStart..characterEnd];
        var skinFolder = root[(root.LastIndexOf('/') + 1)..];
        var assetName = skinFolder.Equals("base", StringComparison.OrdinalIgnoreCase)
            ? character
            : $"{character}_{skinFolder}";
        var fileName = Path.GetFileNameWithoutExtension(normalized);
        var variantMarker = fileName.IndexOf('.');
        var variantSuffix = variantMarker >= 0 ? fileName[variantMarker..] : string.Empty;
        meshCandidates = variantSuffix.Length > 0
            ? [$"{root}/{assetName}{variantSuffix}.skn", $"{root}/{assetName}.skn"]
            : [$"{root}/{assetName}.skn"];
        skeletonCandidates = variantSuffix.Length > 0
            ? [$"{root}/{assetName}{variantSuffix}.skl", $"{root}/{assetName}.skl"]
            : [$"{root}/{assetName}.skl"];
        return true;
    }

    private static bool TryOpenFirstChunk(
        WadFile wad,
        IEnumerable<string> candidates,
        out string resolvedPath,
        out MemoryStream data)
    {
        foreach (var candidate in candidates)
        {
            var hash = XxHash64.HashToUInt64(Encoding.UTF8.GetBytes(candidate));
            if (!wad.Chunks.TryGetValue(hash, out var chunk)) continue;
            using var source = wad.OpenChunk(chunk);
            data = new MemoryStream(Math.Max(0, chunk.UncompressedSize));
            source.CopyTo(data);
            data.Position = 0;
            resolvedPath = candidate;
            return true;
        }
        resolvedPath = string.Empty;
        data = null!;
        return false;
    }

    private static bool TryOpenBestCompanion(
        WadFile wad,
        string animationPath,
        AssetKind kind,
        WadHashResolver hashResolver,
        IReadOnlySet<uint>? animationJointHashes,
        string? pairedPath,
        out string resolvedPath,
        out MemoryStream data)
    {
        var normalizedAnimation = animationPath.Replace('\\', '/').ToLowerInvariant();
        var animationRootIndex = normalizedAnimation.IndexOf("/animations/", StringComparison.Ordinal);
        var animationRoot = animationRootIndex >= 0 ? normalizedAnimation[..animationRootIndex] : string.Empty;
        var characterRoot = GetCharacterRoot(normalizedAnimation);
        var skinRoot = GetSkinRoot(normalizedAnimation);
        var expectedExtension = kind == AssetKind.SkinnedMesh ? ".skn" : ".skl";
        WadChunk? bestChunk = null;
        string? bestPath = null;
        var bestScore = int.MinValue;
        foreach (var chunk in wad.Chunks.Values)
        {
            if (!hashResolver.TryResolve(chunk.PathHash, out var path) || path is null) continue;
            var score = ScoreCompanion(path, expectedExtension, characterRoot, skinRoot, animationRoot, pairedPath);
            if (score <= 0) continue;
            if (kind == AssetKind.Skeleton && animationJointHashes is { Count: > 0 })
                score += ScoreSkeletonAnimationCompatibility(wad, chunk, animationJointHashes);
            if (score < bestScore || score == bestScore && bestPath is not null && path.Length >= bestPath.Length) continue;
            bestChunk = chunk;
            bestPath = path;
            bestScore = score;
        }

        if (bestChunk is null || bestPath is null)
        {
            resolvedPath = string.Empty;
            data = null!;
            return false;
        }

        var selectedChunk = bestChunk.Value;
        using var source = wad.OpenChunk(selectedChunk);
        data = new MemoryStream(Math.Max(0, selectedChunk.UncompressedSize));
        source.CopyTo(data);
        data.Position = 0;
        resolvedPath = bestPath;
        return true;
    }

    private static int ScoreCompanion(
        string? path,
        string extension,
        string characterRoot,
        string skinRoot,
        string animationRoot,
        string? pairedPath)
    {
        if (path is null) return int.MinValue;
        var normalized = path.Replace('\\', '/').ToLowerInvariant();
        if (!normalized.EndsWith(extension, StringComparison.Ordinal)) return int.MinValue;
        var score = 0;
        if (characterRoot.Length > 0 && normalized.StartsWith(characterRoot, StringComparison.Ordinal)) score += 300;
        if (skinRoot.Length > 0 && normalized.StartsWith(skinRoot + "/", StringComparison.Ordinal)) score += 900;
        if (animationRoot.Length > 0 && normalized.StartsWith(animationRoot + "/", StringComparison.Ordinal)) score += 1200;
        if (normalized.Contains("/particles/", StringComparison.Ordinal)) score -= 2000;
        if (normalized.Contains("/animations/", StringComparison.Ordinal)) score -= 500;
        if (normalized.Contains(".skins_", StringComparison.Ordinal)) score -= 50;
        if (!string.IsNullOrWhiteSpace(pairedPath))
        {
            var paired = pairedPath.Replace('\\', '/').ToLowerInvariant();
            var candidateDirectory = normalized[..Math.Max(0, normalized.LastIndexOf('/'))];
            var pairedDirectory = paired[..Math.Max(0, paired.LastIndexOf('/'))];
            if (candidateDirectory.Equals(pairedDirectory, StringComparison.Ordinal)) score += 800;
            if (Path.GetFileNameWithoutExtension(normalized)
                .Equals(Path.GetFileNameWithoutExtension(paired), StringComparison.Ordinal)) score += 1600;
        }
        return score;
    }

    private static int ScoreSkeletonAnimationCompatibility(
        WadFile wad,
        WadChunk chunk,
        IReadOnlySet<uint> animationJointHashes)
    {
        try
        {
            using var source = wad.OpenChunk(chunk);
            using var data = new MemoryStream(Math.Max(0, chunk.UncompressedSize));
            source.CopyTo(data);
            data.Position = 0;
            var rig = new RigResource(data);
            var overlap = rig.Joints.Count(joint => animationJointHashes.Contains(Elf.HashLower(joint.Name)));
            if (overlap == 0) return -2000;
            var coverage = overlap / (float)animationJointHashes.Count;
            return overlap * 8 + (int)(coverage * 1200);
        }
        catch
        {
            return -4000;
        }
    }

    private static string GetCharacterRoot(string path)
    {
        const string marker = "assets/characters/";
        var start = path.IndexOf(marker, StringComparison.Ordinal);
        if (start < 0) return string.Empty;
        var end = path.IndexOf('/', start + marker.Length);
        return end < 0 ? string.Empty : path[..(end + 1)];
    }

    private static string GetSkinRoot(string path)
    {
        var marker = path.IndexOf("/skins/", StringComparison.Ordinal);
        if (marker < 0) return string.Empty;
        var end = path.IndexOf('/', marker + "/skins/".Length);
        return end < 0 ? string.Empty : path[..end];
    }

    private static BinPreviewData LoadBin(
        string path,
        string archivePath,
        Stream data,
        WadFile wad,
        CancellationToken cancellationToken)
    {
        var bin = new BinTree(data);
        var objects = new List<BinObjectPreview>(bin.Objects.Count);
        foreach (var item in bin.Objects.OrderBy(item => item.Key))
        {
            cancellationToken.ThrowIfCancellationRequested();
            var properties = item.Value.Properties.Values
                .OrderBy(property => property.NameHash)
                .Select(property => new BinPropertyPreview(
                    property.NameHash,
                    property.Type.ToString(),
                    FormatProperty(property)))
                .ToArray();
            objects.Add(new BinObjectPreview(item.Value.PathHash, item.Value.ClassHash, properties));
        }

        var particleSystems = VfxBinParser.Parse(bin);
        ResolveParticleTextures(archivePath, wad, particleSystems, cancellationToken);
        return new BinPreviewData(
            path,
            bin.IsOverride,
            bin.Dependencies.Count,
            bin.Dependencies,
            objects,
            particleSystems);
    }

    private static void ResolveParticleTextures(
        string archivePath,
        WadFile wad,
        IReadOnlyList<ParticleSystemDefinition> systems,
        CancellationToken cancellationToken)
    {
        LoadParticleMeshes(wad, systems.SelectMany(system => system.AllEmitters()));
        var maps = systems.SelectMany(system => system.AllEmitters()).SelectMany(e => e.TextureMaps()).Distinct().ToArray();
        var cache = new Dictionary<string, ParticleTextureData?>(StringComparer.OrdinalIgnoreCase);
        foreach (var map in maps)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (map.Hash != 0)
            {
                map.Image = DecodeTexture(wad, map.Hash);
                continue;
            }
            if (map.Path is {} path && !cache.ContainsKey(path))
                cache[path] = TryLoadParticleTexture(wad, path);
        }

        var unresolved = cache.Where(item => item.Value is null).Select(item => item.Key).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var finalDirectory = FindFinalDirectory(archivePath);
        if (unresolved.Count > 0 && finalDirectory is not null)
        {
            foreach (var candidateArchive in Directory.EnumerateFiles(finalDirectory, "*.wad.client", SearchOption.AllDirectories))
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (Path.GetFullPath(candidateArchive).Equals(Path.GetFullPath(archivePath), StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    using var sharedWad = new WadFile(candidateArchive);
                    foreach (var texturePath in unresolved.ToArray())
                    {
                        if (TryLoadParticleTexture(sharedWad, texturePath) is not { } texture) continue;
                        cache[texturePath] = texture;
                        unresolved.Remove(texturePath);
                    }
                }
                catch
                {
                    // Unreadable unrelated archives do not block the selected preview.
                }
                if (unresolved.Count == 0) break;
            }
        }

        foreach (var map in maps)
            if (map.Path is {} path && map.Hash == 0) map.Image = cache.GetValueOrDefault(path);
    }

    private static ParticleTextureData? TryLoadParticleTexture(WadFile wad, string texturePath)
    {
        return TexturePathCandidates(texturePath).Select(path => DecodeTexture(wad, AssetHash(path))).FirstOrDefault(t => t != null);
    }

    private static ParticleTextureData? DecodeTexture(WadFile wad, ulong pathHash)
    {
        if (wad.Chunks.TryGetValue(pathHash, out var chunk))
        {
            try
            {
                using var source = wad.OpenChunk(chunk);
                using var data = new MemoryStream(Math.Max(0, chunk.UncompressedSize));
                source.CopyTo(data);
                data.Position = 0;
                var texture = Texture.Load(data);
                if (texture.Mips.Length == 0) return null;
                var mip = texture.Mips.OrderByDescending(item => item.Width * item.Height).First();
                var pixels = new byte[checked(mip.Width * mip.Height * 4)];
                var offset = 0;
                for (var y = 0; y < mip.Height; y++)
                for (var x = 0; x < mip.Width; x++)
                {
                    var color = mip.Span[y, x];
                    pixels[offset++] = color.r;
                    pixels[offset++] = color.g;
                    pixels[offset++] = color.b;
                    pixels[offset++] = color.a;
                }
                return new ParticleTextureData(mip.Width, mip.Height, pixels);
            }
            catch
            {
                // A missing or unsupported texture uses the renderer's neutral fallback.
            }
        }
        return null;
    }

    private static IEnumerable<string> TexturePathCandidates(string texturePath)
    {
        var normalized = texturePath.Replace('\\', '/').TrimStart('/').ToLowerInvariant();
        yield return normalized;
        var extension = Path.GetExtension(normalized);
        if (!extension.Equals(".tex", StringComparison.OrdinalIgnoreCase))
            yield return Path.ChangeExtension(normalized, ".tex").Replace('\\', '/');
    }

    private static string? FindFinalDirectory(string archivePath)
    {
        var directory = new DirectoryInfo(Path.GetDirectoryName(archivePath)!);
        while (directory is not null)
        {
            if (directory.Name.Equals("FINAL", StringComparison.OrdinalIgnoreCase)) return directory.FullName;
            directory = directory.Parent;
        }
        return Path.GetDirectoryName(archivePath);
    }

    private static string FormatProperty(BinTreeProperty property, int depth = 0)
    {
        if (depth > 2)
        {
            return "…";
        }

        return property switch
        {
            BinTreeContainer container => $"{container.Elements.Count:N0} items",
            BinTreeMap map => $"{map.Count:N0} entries",
            BinTreeStruct structure => $"class 0x{structure.ClassHash:x8}, {structure.Properties.Count:N0} properties",
            BinTreeOptional optional => optional.Value is null ? "None" : FormatProperty(optional.Value, depth + 1),
            _ => FormatScalarValue(property)
        };
    }

    private static string FormatScalarValue(BinTreeProperty property)
    {
        var valueProperty = property.GetType().GetProperty(
            "Value",
            BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly);
        if (valueProperty?.GetValue(property) is not { } value)
        {
            return "—";
        }

        return value switch
        {
            string text => text.Length <= 160 ? text : $"{text[..157]}…",
            float number => number.ToString("0.#####", CultureInfo.InvariantCulture),
            double number => number.ToString("0.#####", CultureInfo.InvariantCulture),
            Vector2 vector => $"({vector.X:0.###}, {vector.Y:0.###})",
            Vector3 vector => $"({vector.X:0.###}, {vector.Y:0.###}, {vector.Z:0.###})",
            Vector4 vector => $"({vector.X:0.###}, {vector.Y:0.###}, {vector.Z:0.###}, {vector.W:0.###})",
            _ => value.ToString() ?? "—"
        };
    }
}
