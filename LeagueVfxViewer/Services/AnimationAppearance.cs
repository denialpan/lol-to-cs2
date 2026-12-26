using System.IO;
using System.IO.Hashing;
using System.Text;
using LeagueToolkit.Core.Meta;
using LeagueToolkit.Core.Meta.Properties;
using LeagueToolkit.Core.Wad;
using LeagueToolkit.Hashing;
using LeagueVfxViewer.Models;

namespace LeagueVfxViewer.Services;

public sealed partial class AssetPreviewService
{
    private static ulong AssetHash(string path) =>
        XxHash64.HashToUInt64(Encoding.UTF8.GetBytes(path.Replace('\\', '/').ToLowerInvariant()));

    private static ulong Link(BinTreeProperty? value) => value switch
    {
        BinTreeWadChunkLink link => link.Value,
        BinTreeString path => AssetHash(path.Value),
        _ => 0
    };

    private static BinTreeProperty? Field(Dictionary<uint, BinTreeProperty> fields, string name) =>
        fields.GetValueOrDefault(Fnv1a.HashLower(name));

    // Skin files can contain newer material types unsupported by LeagueToolkit.
    // Read length-delimited objects independently so one material cannot hide the rig's effects.
    private static IEnumerable<BinTree> ReadObjects(WadFile wad, string path, List<string>? dependencies,
        CancellationToken token) => ReadObjects(wad, AssetHash(path), dependencies, token,
            path.Contains("/animations/", StringComparison.OrdinalIgnoreCase));

    private static IEnumerable<BinTree> ReadObjects(WadFile wad, ulong hash, List<string>? dependencies,
        CancellationToken token, bool includeOther = false)
    {
        if (!wad.Chunks.TryGetValue(hash, out var chunk)) yield break;
        using var source = wad.OpenChunk(chunk);
        using var data = new MemoryStream();
        source.CopyTo(data);
        data.Position = 0;
        using var reader = new BinaryReader(data);
        if (data.Length < 12 || reader.ReadUInt32() != 0x504f5250) yield break;
        var version = reader.ReadUInt32();
        int links = version >= 2 ? reader.ReadInt32() : 0;
        for (int i = 0; i < links; i++)
        {
            var name = Encoding.UTF8.GetString(reader.ReadBytes(reader.ReadUInt16()));
            dependencies?.Add(name);
        }
        int count = reader.ReadInt32();
        if (count < 0 || count > (data.Length - data.Position) / 8) yield break;
        var types = new uint[count];
        for (int i = 0; i < count; i++) types[i] = reader.ReadUInt32();
        foreach (var type in types)
        {
            token.ThrowIfCancellationRequested();
            int size = reader.ReadInt32();
            if (size < 0 || size > data.Length - data.Position) yield break;
            if (type is not (0x9b67e9f6 or 0xef3a0f33 or 0x45cd899f) && !includeOther)
            {
                data.Position += size;
                continue;
            }
            using var single = new MemoryStream();
            using var writer = new BinaryWriter(single);
            writer.Write("PROP"u8);
            writer.Write(3);
            writer.Write(0);
            writer.Write(1);
            writer.Write(type);
            writer.Write(size);
            writer.Write(reader.ReadBytes(size));
            single.Position = 0;
            BinTree tree;
            try { tree = new BinTree(single); }
            catch (Exception e) when (e is InvalidOperationException or IOException or ArgumentException or NotSupportedException) { continue; }
            yield return tree;
        }
    }

    private static IEnumerable<(ulong Animation, uint Effect, Dictionary<uint, BinTreeProperty> Fields)>
        ReadActionEvents(WadFile wad, string skin, Dictionary<uint, uint> resources, CancellationToken token)
    {
        var graph = skin.Replace("/skins/", "/animations/");
        foreach (var tree in ReadObjects(wad, graph, null, token))
        foreach (var obj in tree.Objects.Values)
        {
            if (Field(obj.Properties, "mClipDataMap") is not BinTreeMap clips) continue;
            foreach (var clip in clips.Values.OfType<BinTreeStruct>())
            {
                token.ThrowIfCancellationRequested();
                if (Field(clip.Properties, "mAnimationResourceData") is not BinTreeStruct resource ||
                    Field(clip.Properties, "mEventDataMap") is not BinTreeMap triggers) continue;
                var hash = Link(Field(resource.Properties, "mAnimationFilePath"));
                foreach (var trigger in triggers.Values.OfType<BinTreeStruct>())
                    if (Field(trigger.Properties, "mEffectKey") is BinTreeHash key)
                        yield return (hash, resources.GetValueOrDefault(key.Value, key.Value), trigger.Properties);
            }
        }
    }

    private static void ReadResolver(Dictionary<uint, BinTreeProperty> fields, Dictionary<uint, uint> resources)
    {
        if (fields.GetValueOrDefault(0xd2f58721) is BinTreeMap resolver)
            foreach (var pair in resolver)
                if (pair.Key is BinTreeHash key && pair.Value is BinTreeObjectLink target)
                    resources.TryAdd(key.Value, target.Value);
    }

    public static HashSet<ulong> FindParticleAnimations(string archive, IEnumerable<ChunkInfo> clips, CancellationToken token)
    {
        using var wad = new WadFile(archive);
        var matches = new HashSet<ulong>();
        var shared = new Dictionary<string, (HashSet<uint> Effects, Dictionary<uint, uint> Resources)>(StringComparer.OrdinalIgnoreCase);
        var groups = clips.GroupBy(c => GetSkinBinCandidates(c.ResolvedPath!)
            .FirstOrDefault(p => wad.Chunks.ContainsKey(AssetHash(p))));
        foreach (var group in groups)
        {
            if (group.Key is not { } skin) continue;
            token.ThrowIfCancellationRequested();
            try
            {
                var resources = new Dictionary<uint, uint>();
                var dependencies = new List<string>();
                var effects = new HashSet<uint>();
                foreach (var tree in ReadObjects(wad, skin, dependencies, token))
                {
                    ReadResolver(tree.Objects.Values.First().Properties, resources);
                    effects.UnionWith(VfxBinParser.Parse(tree).Select(s => s.PathHash));
                }
                foreach (var path in dependencies.Distinct(StringComparer.OrdinalIgnoreCase))
                {
                    if (!shared.TryGetValue(path, out var metadata))
                    {
                        metadata = ([], []);
                        foreach (var tree in ReadObjects(wad, path, null, token))
                        {
                            ReadResolver(tree.Objects.Values.First().Properties, metadata.Resources);
                            metadata.Effects.UnionWith(VfxBinParser.Parse(tree).Select(s => s.PathHash));
                        }
                        shared[path] = metadata;
                    }
                    foreach (var (key, target) in metadata.Resources) resources.TryAdd(key, target);
                    effects.UnionWith(metadata.Effects);
                }
                var available = group.Select(c => c.PathHash).ToHashSet();
                foreach (var (hash, effect, _) in ReadActionEvents(wad, skin, resources, token))
                    if (available.Contains(hash) && effects.Contains(effect)) matches.Add(hash);
            }
            catch (Exception e) when (e is IOException or InvalidOperationException or ArgumentException or NotSupportedException)
            {
                System.Diagnostics.Debug.WriteLine(e);
            }
        }
        return matches;
    }

    private static (List<ParticleSystemDefinition> Systems, Dictionary<string, ParticleTextureData> Textures)
        LoadAppearance(WadFile wad, string animation, string[] bones, CancellationToken token)
    {
        var textures = new Dictionary<string, ParticleTextureData>(StringComparer.OrdinalIgnoreCase);
        var systems = new List<ParticleSystemDefinition>();
        var skin = GetSkinBinCandidates(animation).FirstOrDefault(p => wad.Chunks.ContainsKey(AssetHash(p)));
        if (skin == null) return (systems, textures);
        var cache = new Dictionary<ulong, ParticleTextureData?>();
        ParticleTextureData? TextureFor(ulong hash)
        {
            if (!cache.TryGetValue(hash, out var value)) cache[hash] = value = DecodeTexture(wad, hash);
            return value;
        }
        var dependencies = new List<string>();
        var resources = new Dictionary<uint, uint>();
        var events = new List<ParticleEmitterDefinition>();
        try
        {
            foreach (var path in new[] { skin }.Concat(dependencies.Distinct(StringComparer.OrdinalIgnoreCase)))
                foreach (var tree in ReadObjects(wad, path, path == skin ? dependencies : null, token))
                {
                    var obj = tree.Objects.Values.First();
                    if (Field(obj.Properties, "skinMeshProperties") is BinTreeStruct model)
                    {
                        if (TextureFor(Link(Field(model.Properties, "texture"))) is { } diffuse) textures[""] = diffuse;
                        if (Field(model.Properties, "materialOverride") is BinTreeContainer overrides)
                            foreach (var entry in overrides.Elements.OfType<BinTreeStruct>())
                                if (Field(entry.Properties, "submesh") is BinTreeString part &&
                                    TextureFor(Link(Field(entry.Properties, "texture"))) is { } map) textures[part.Value] = map;
                    }
                    ReadResolver(obj.Properties, resources);
                    if (obj.ClassHash == 0x45cd899f) systems.AddRange(VfxBinParser.Parse(tree));
                }
            LoadParticleMeshes(wad, systems.SelectMany(s => s.Emitters));
            foreach (var map in systems.SelectMany(s => s.Emitters).SelectMany(e => e.TextureMaps()))
            {
                token.ThrowIfCancellationRequested();
                if (map.Hash != 0) map.Image = TextureFor(map.Hash);
                else if (map.Path is { } path)
                    map.Image = TexturePathCandidates(path).Select(p => TextureFor(AssetHash(p))).FirstOrDefault(t => t != null);
            }
            var animationHash = AssetHash(animation);
            var seen = new HashSet<(uint, int, float, float)>();
            foreach (var (hash, effect, fields) in ReadActionEvents(wad, skin, resources, token))
            {
                if (hash != animationHash) continue;
                var system = systems.FirstOrDefault(s => s.PathHash == effect);
                if (system == null) continue;
                float start = (Field(fields, "mStartFrame") as BinTreeF32)?.Value / 30f ?? 0;
                float end = (Field(fields, "mEndFrame") as BinTreeF32)?.Value / 30f ?? float.PositiveInfinity;
                var targets = (fields.GetValueOrDefault(0x60645d6au) as BinTreeContainer)?.Elements
                    .OfType<BinTreeStruct>().Select(t => Field(t.Properties, "mBoneName")).OfType<BinTreeHash>()
                    .Select(h => Array.FindIndex(bones, b => Fnv1a.HashLower(b) == h.Value)) ?? [];
                foreach (int joint in targets.DefaultIfEmpty(-1))
                    if (seen.Add((system.PathHash, joint, start, end)))
                        events.AddRange(system.Emitters.Select(e => e.ForEvent(joint, start, end > start ? end : float.PositiveInfinity)));
            }
        }
        catch (Exception e) when (e is IOException or InvalidOperationException or ArgumentException or NotSupportedException)
        {
            System.Diagnostics.Debug.WriteLine(e);
        }
        if (systems.Count > 0) systems.Insert(0, new ParticleSystemDefinition("Off", 0, []));
        if (events.Count > 0) systems.Insert(0, new ParticleSystemDefinition("Action", 0, events) { IsAction = true });
        return (systems, textures);
    }
}
