namespace LeagueVfxViewer.Source2;

// Only files seen during the confirmation scan are eligible for deletion.
public sealed class LeagueCleanup
{
    private readonly List<string> _files = [];
    private readonly List<string> _folders = [];
    public string ContentAddon { get; }
    public string GameAddon { get; }
    public int SourceCount { get; }
    public int CompiledCount => _files.Count - SourceCount;

    public static bool IsContentAddon(string path)
    {
        if (!Path.IsPathFullyQualified(path) || !Directory.Exists(path)) return false;
        var addon = new DirectoryInfo(Path.TrimEndingDirectorySeparator(path));
        return addon.Parent?.Name.Equals("csgo_addons", StringComparison.OrdinalIgnoreCase) == true &&
            addon.Parent.Parent is { Parent: not null } content &&
            content.Name.Equals("content", StringComparison.OrdinalIgnoreCase);
    }

    public LeagueCleanup(string path)
    {
        if (!IsContentAddon(path)) throw new ArgumentException("Select a CS2 content addon first.");
        var addon = new DirectoryInfo(Path.TrimEndingDirectorySeparator(path));
        ContentAddon = addon.FullName;
        GameAddon = Path.Combine(addon.Parent!.Parent!.Parent!.FullName, "game", "csgo_addons", addon.Name);
        Scan(ContentAddon);
        SourceCount = _files.Count;
        Scan(GameAddon);
    }

    private static void CheckPath(string path)
    {
        for (var dir = new DirectoryInfo(path); dir != null; dir = dir.Parent)
            if ((File.GetAttributes(dir.FullName) & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Cleanup cannot follow a link or junction at {dir.FullName}.");
    }

    private void Scan(string addon)
    {
        foreach (var root in new[] { Path.Combine(addon, "particles", "league"),
                                    Path.Combine(addon, "materials", "particle", "league") })
            if (Directory.Exists(root)) Visit(root, false);
        var models = Path.Combine(addon, "models", "league");
        if (Directory.Exists(models)) Visit(models, true);
    }

    private void Visit(string path, bool models)
    {
        CheckPath(path);
        foreach (var item in new DirectoryInfo(path).EnumerateFileSystemInfos())
        {
            if ((item.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException($"Cleanup cannot follow a link or junction at {item.FullName}.");
            if (item is DirectoryInfo) Visit(item.FullName, models);
            else if (models ? item.Extension.ToLowerInvariant() is ".vmdl" or ".vmdl_c" or ".dmx" :
                     item.Extension.ToLowerInvariant() is ".vpcf" or ".vpcf_c" or ".vtex" or ".vtex_c"
                     or ".vmat" or ".vmat_c" or ".mks" or ".png" or ".tga" or ".vts" ||
                     item.Name.Equals("report.txt", StringComparison.OrdinalIgnoreCase))
                _files.Add(item.FullName);
        }
        _folders.Add(path);
    }

    public int Delete()
    {
        int removed = 0;
        var failures = new List<string>();
        var byFolder = _files.ToLookup(file => Path.GetDirectoryName(file));
        foreach (var folder in _folders)
        {
            try
            {
                CheckPath(folder);
                foreach (var file in byFolder[folder])
                {
                    try
                    {
                        File.Delete(file);
                        removed++;
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        failures.Add(ex.Message);
                    }
                }
                if (!Directory.EnumerateFileSystemEntries(folder).Any()) Directory.Delete(folder);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                failures.Add(ex.Message);
            }
        }
        if (failures.Count > 0)
            throw new IOException($"Removed {removed} files with {failures.Count} errors. {failures[0]}");
        return removed;
    }
}
