using System.IO;

namespace LeagueVfxViewer.Models;

public sealed record ArchiveInfo(
    string Name,
    string FullPath,
    string RelativePath,
    int ChunkCount,
    long FileSize,
    string? Error)
{
    public string? ChampionName
    {
        get
        {
            var normalized = RelativePath.Replace('\\', '/');
            if (!normalized.StartsWith("Champions/", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            var name = Path.GetFileName(normalized);
            var wadIndex = name.IndexOf(".wad.client", StringComparison.OrdinalIgnoreCase);
            if (wadIndex > 0) name = name[..wadIndex];
            var localeIndex = name.IndexOf('.');
            return localeIndex > 0 ? name[..localeIndex] : name;
        }
    }

    public string LibraryLabel => (ChampionName == null ? RelativePath : Name)
        .Replace(".wad.client", "", StringComparison.OrdinalIgnoreCase);

    public string ChunkCountDisplay => Error is null ? ChunkCount.ToString("N0") : "Unreadable";
    public string FileSizeDisplay => FormatBytes(FileSize);
    public string Status => Error ?? "Ready";

    private static string FormatBytes(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return $"{value:0.##} {units[unit]}";
    }
}
