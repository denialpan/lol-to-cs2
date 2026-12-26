using System.IO;
using System.Text.Json;
using LeagueVfxViewer.Models;

namespace LeagueVfxViewer.Services;

public sealed record QueuedSystem(string Archive, uint Id, string Name);

// Store library references only. Resolve them against the current installation
// so queued systems survive restarts and moves without retaining texture data.
public sealed class ParticleExportQueue
{
    private readonly string _path;
    private readonly ArchiveInfo[] _archives;
    private readonly WadHashResolver _resolver;
    public IReadOnlyList<QueuedSystem> Items { get; private set; } = [];
    public string? LoadError { get; }

    public ParticleExportQueue(ArchiveInfo[] archives, WadHashResolver resolver, string? path = null)
    {
        _archives = archives;
        _resolver = resolver;
        _path = path ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LeagueVfxViewer", "particle-export-queue.json");
        try
        {
            if (!File.Exists(_path)) return;
            var items = JsonSerializer.Deserialize<QueuedSystem[]>(File.ReadAllText(_path));
            if (items == null || items.Any(i => i == null || string.IsNullOrWhiteSpace(i.Archive) || string.IsNullOrWhiteSpace(i.Name)))
                throw new InvalidDataException("Invalid particle system list.");
            if (items.Select(i => ParticleExport.EffectFolder(i.Name)).Distinct().Count() != items.Length)
                throw new InvalidDataException("Multiple systems share an export folder.");
            Items = items;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidDataException)
        {
            LoadError = $"Could not load {_path}. {ex.Message}";
        }
    }

    public void Add(QueuedSystem item)
    {
        if (Items.Any(i => i.Id == item.Id && i.Archive.Equals(item.Archive, StringComparison.OrdinalIgnoreCase))) return;
        var conflict = Items.FirstOrDefault(i => ParticleExport.EffectFolder(i.Name) == ParticleExport.EffectFolder(item.Name));
        if (conflict != null) throw new ArgumentException($"Shares an export folder with {conflict.Name}. Remove that entry first.");
        Save([.. Items, item]);
    }

    public void Remove(QueuedSystem item) => Save(Items.Where(i => i != item).ToArray());

    private void Save(QueuedSystem[] items)
    {
        if (LoadError != null) throw new IOException(LoadError);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(_path))!);
        var temp = _path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temp, JsonSerializer.Serialize(items));
            File.Move(temp, _path, overwrite: true);
            Items = items;
        }
        finally { File.Delete(temp); }
    }

    // Each run scans each archive at most once. Load one effect at a time.
    internal Func<QueuedSystem, ParticleSystemDefinition> CreateLoader()
    {
        var catalogs = new Dictionary<string, AssetPreviewService.ParticleCatalog>(StringComparer.OrdinalIgnoreCase);
        return item =>
        {
            if (!catalogs.TryGetValue(item.Archive, out var catalog))
            {
                var archive = _archives.FirstOrDefault(a => a.RelativePath.Equals(item.Archive, StringComparison.OrdinalIgnoreCase))
                    ?? throw new FileNotFoundException($"Source unavailable: {item.Archive}");
                catalog = new(archive.FullPath, _resolver);
                catalog.Scan(default);
                catalogs.Add(item.Archive, catalog);
            }
            var entry = catalog.Entries.FirstOrDefault(e => e.Id == item.Id && e.Name.Equals(item.Name, StringComparison.OrdinalIgnoreCase))
                ?? throw new InvalidDataException($"System no longer present in {item.Archive}.");
            return catalog.Load(entry, default);
        };
    }
}
