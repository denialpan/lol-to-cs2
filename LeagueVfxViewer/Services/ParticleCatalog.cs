using System.IO;
using LeagueToolkit.Core.Wad;
using LeagueVfxViewer.Models;

namespace LeagueVfxViewer.Services;

public sealed record ParticleEntry(string Name, uint Id, ulong Bin, string Source, int EmitterCount, int ChildCount)
{
    public string Label => $"{Name}  ·  {EmitterCount} emitters";
}

public sealed partial class AssetPreviewService
{
    private static void LoadParticleMeshes(WadFile wad, IEnumerable<ParticleEmitterDefinition> emitters)
    {
        var cache = new Dictionary<ulong, MeshCorner[]?>();
        foreach (var e in emitters)
        {
            if (e.MeshPath is not {} path || !path.EndsWith(".scb", StringComparison.OrdinalIgnoreCase) ||
                (e.AtlasColumns != 1 || e.AtlasRows != 1) && e.FrameCount > 1) continue;
            var hash = AssetHash(path);
            if (!wad.Chunks.TryGetValue(hash, out var chunk)) continue;
            if (!cache.TryGetValue(hash, out var mesh))
            {
                try
                {
                    using var stream = wad.OpenChunk(chunk);
                    using var buffer = new MemoryStream();
                    stream.CopyTo(buffer);
                    buffer.Position = 0;
                    mesh = ParticleMesh.Read(buffer);
                }
                catch (Exception ex) when (ex is IOException or InvalidDataException or ArgumentException or IndexOutOfRangeException or NotSupportedException)
                {
                    mesh = null;
                }
                cache[hash] = mesh;
            }
            e.Scb = mesh;
            if (mesh == null || e.DirectionOriented || e.AtlasColumns != 1 || e.AtlasRows != 1) continue;
            if (e.BirthRotation.Constant is not { X: 0, Z: 0 })
            {
                e.Mesh = ParticleMesh.CameraProjection(mesh, e);
                continue;
            }
            var yaw = e.BirthRotation.Probabilities.ElementAtOrDefault(1);
            bool randomYaw = yaw is { Keys.Count: > 1 };
            if (randomYaw && ((yaw!.Keys.Max(k => k.Value) - yaw.Keys.Min(k => k.Value)) * Math.Abs(e.BirthRotation.Constant.Y) < 359.99f ||
                !e.UniformScale && (e.BirthScale.Constant.X != e.BirthScale.Constant.Z ||
                    e.Scale.Keys.Any(k => k.Value.X != k.Value.Z)))) continue;
            e.Mesh = ParticleMesh.Fit(mesh, e, randomYaw);
        }
    }

    public sealed class ParticleCatalog(string archive, WadHashResolver resolver)
    {
        private readonly Dictionary<uint, ParticleEntry> _entries = [];
        private readonly List<(string Path, Dictionary<uint,uint> Links)> _resources = [];
        public IReadOnlyCollection<ParticleEntry> Entries => _entries.Values;
        public int Skipped { get; private set; }

        public void Scan(CancellationToken token, Action<ParticleEntry, ParticleSystemDefinition>? inspect = null)
        {
            using var wad = new WadFile(archive);
            foreach (var chunk in wad.Chunks.Values)
            {
                token.ThrowIfCancellationRequested();
                resolver.TryResolve(chunk.PathHash, out var path);
                if (path != null && !path.EndsWith(".bin", StringComparison.OrdinalIgnoreCase)) continue;
                try
                {
                    if (path == null)
                    {
                        using var stream = wad.OpenChunk(chunk);
                        var header = new byte[4];
                        if (stream.ReadAtLeast(header, 4, false) != 4 || !header.AsSpan().SequenceEqual("PROP"u8)) continue;
                    }
                    foreach (var tree in ReadObjects(wad, chunk.PathHash, null, token))
                    {
                        var obj = tree.Objects.Values.First();
                        if (obj.ClassHash == 0xef3a0f33)
                        {
                            var links = new Dictionary<uint,uint>();
                            ReadResolver(obj.Properties, links);
                            _resources.Add((path ?? "", links));
                        }
                        if (VfxBinParser.Describe(tree, chunk.PathHash, path ?? $"0x{chunk.PathHash:x16}") is {} entry)
                        {
                            if (_entries.TryAdd(entry.Id, entry) && inspect != null)
                            {
                                var system = VfxBinParser.Parse(tree).FirstOrDefault();
                                // A report writer failure must not be swallowed as a bad archive chunk.
                                if (system != null)
                                {
                                    // Only these mappings depend on the asset contents.
                                    LoadParticleMeshes(wad, system.Emitters);
                                    LoadMaps(wad, system.Emitters.Where(e => e.IsDistortion || e.Scb != null), token);
                                    try { inspect(entry, system); }
                                    catch (Exception ex) { throw new ApplicationException($"Audit failed for {entry.Name}", ex); }
                                }
                                else Skipped++;
                            }
                        }
                    }
                }
                catch (Exception e) when (e is IOException or InvalidOperationException or ArgumentException or NotSupportedException or OverflowException)
                {
                    Skipped++;
                }
            }
        }

        private ParticleEntry? ChildTarget(ParticleEntry parent, ParticleChild child)
        {
            if (_entries.TryGetValue(child.Effect, out var direct)) return direct;
            if (child.Name.Length > 0 && Entries.FirstOrDefault(e =>
                e.Name.Equals(child.Name, StringComparison.OrdinalIgnoreCase)) is {} named) return named;
            var skin = System.Text.RegularExpressions.Regex.Match(parent.Name, @"^(.+?)_(Base|Skin(\d+))_",
                System.Text.RegularExpressions.RegexOptions.IgnoreCase);
            var number = int.TryParse(skin.Groups[3].Value, out var n) ? n : 0;
            var preferred = $"characters/{skin.Groups[1].Value}/skins/skin{number}.bin";
            var candidates = new HashSet<uint>();
            foreach (var (path, links) in _resources)
            {
                if (!links.TryGetValue(child.Key, out var hash) || !_entries.TryGetValue(hash, out var item)) continue;
                if (skin.Success && path.EndsWith(preferred, StringComparison.OrdinalIgnoreCase)) return item;
                candidates.Add(hash);
            }
            if (candidates.Count == 1) return _entries[candidates.First()];
            return skin.Success ? candidates.Select(id => _entries[id]).FirstOrDefault(e =>
                e.Name.StartsWith(skin.Value, StringComparison.OrdinalIgnoreCase)) : null;
        }

        public ParticleSystemDefinition Load(ParticleEntry entry, CancellationToken token)
        {
            using var wad = new WadFile(archive);
            var systems = new Dictionary<uint, ParticleSystemDefinition>();
            var visited = new HashSet<uint>();
            var loaded = new Dictionary<ulong, Dictionary<uint, LeagueToolkit.Core.Meta.BinTree>>();
            ParticleSystemDefinition? Resolve(ParticleEntry item, int depth)
            {
                token.ThrowIfCancellationRequested();
                if (depth > 12) return null;
                if (!loaded.TryGetValue(item.Bin, out var objects))
                {
                    loaded[item.Bin] = objects = [];
                    foreach (var tree in ReadObjects(wad, item.Bin, null, token))
                        objects.TryAdd(tree.Objects.Values.First().PathHash, tree);
                }
                if (!systems.TryGetValue(item.Id, out var current))
                {
                    if (!objects.TryGetValue(item.Id, out var tree)) return null;
                    current = VfxBinParser.Parse(tree).FirstOrDefault();
                    if (current == null) return null;
                    systems[item.Id] = current;
                }
                if (!visited.Add(item.Id)) return current;
                foreach (var child in current.Emitters.SelectMany(e => e.Children))
                {
                    var target = ChildTarget(item, child);
                    if (target != null) child.System = Resolve(target, depth + 1);
                }
                return current;
            }
            var root = Resolve(entry, 0) ?? throw new InvalidDataException("Particle system unavailable.");
            LoadParticleMeshes(wad, root.AllEmitters());
            LoadMaps(wad, root.AllEmitters(), token);
            return root;
        }

        private static void LoadMaps(WadFile wad, IEnumerable<ParticleEmitterDefinition> emitters, CancellationToken token)
        {
            var cache = new Dictionary<ulong,ParticleTextureData?>();
            foreach (var map in emitters.SelectMany(e => e.TextureMaps()))
            {
                token.ThrowIfCancellationRequested();
                IEnumerable<ulong> hashes = map.Hash != 0 ? [map.Hash] :
                    map.Path is {} path ? TexturePathCandidates(path).Select(AssetHash) : [];
                foreach (var hash in hashes)
                {
                    if (!cache.TryGetValue(hash, out var texture))
                        cache[hash] = texture = DecodeTexture(wad, hash);
                    if (texture == null) continue;
                    map.Image = texture;
                    break;
                }
            }
        }
    }
}
