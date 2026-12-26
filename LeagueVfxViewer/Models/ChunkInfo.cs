using System.IO;

namespace LeagueVfxViewer.Models;

public sealed record ChunkInfo(
    ulong PathHash,
    string? ResolvedPath,
    AssetKind Kind,
    string? ChampionName,
    ChampionContentTags Tags,
    int CompressedSize,
    int UncompressedSize,
    string Compression,
    bool IsDuplicated)
{
    public string HashDisplay => $"0x{PathHash:x16}";
    public string PathDisplay => ResolvedPath ?? HashDisplay;
    public string FileName => ResolvedPath is null ? $"{PathHash:x16}.bin" : Path.GetFileName(ResolvedPath);
    public string TypeDisplay => Kind.ToDisplayName();
    public string ContextDisplay
    {
        get
        {
            var context = LeagueVfxViewer.Services.ChampionContentClassifier.ToContextDisplay(Tags);
            var slot = LeagueVfxViewer.Services.ChampionContentClassifier.IdentifyAbilitySlot(ResolvedPath);
            return slot is null ? context : $"{slot} · {context}";
        }
    }
    public bool IsResolved => ResolvedPath is not null;
    public string CompressedSizeDisplay => FormatBytes(CompressedSize);
    public string UncompressedSizeDisplay => FormatBytes(UncompressedSize);
    public string RatioDisplay => UncompressedSize == 0
        ? "—"
        : $"{(double)CompressedSize / UncompressedSize:P0}";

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
