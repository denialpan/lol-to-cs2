using System.IO;
using LeagueToolkit.Core.Wad;
using LeagueVfxViewer.Models;

namespace LeagueVfxViewer.Services;

public sealed class LeagueContentService
{
    private readonly WadHashResolver _hashResolver;

    public LeagueContentService(WadHashResolver hashResolver)
    {
        _hashResolver = hashResolver;
    }

    public IReadOnlyList<ArchiveInfo> ScanArchives(string installRoot)
    {
        var finalDirectory = LeagueInstallLocator.GetFinalDirectory(installRoot);
        var archives = new List<ArchiveInfo>();

        foreach (var path in Directory.EnumerateFiles(finalDirectory, "*.wad.client", SearchOption.AllDirectories))
        {
            var file = new FileInfo(path);
            try
            {
                using var wad = new WadFile(path);
                archives.Add(new ArchiveInfo(
                    file.Name,
                    path,
                    Path.GetRelativePath(finalDirectory, path),
                    wad.Chunks.Count,
                    file.Length,
                    null));
            }
            catch (Exception exception)
            {
                archives.Add(new ArchiveInfo(
                    file.Name,
                    path,
                    Path.GetRelativePath(finalDirectory, path),
                    0,
                    file.Length,
                    exception.Message));
            }
        }

        return archives
            .OrderBy(archive => archive.RelativePath, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public IReadOnlyList<ChunkInfo> ReadChunks(string archivePath)
    {
        using var wad = new WadFile(archivePath);
        var chunks = new List<ChunkInfo>(wad.Chunks.Count);
        foreach (var chunk in wad.Chunks.Values)
        {
            _hashResolver.TryResolve(chunk.PathHash, out var path);
            var kind = LeagueAssetDetector.FromPath(path);
            if (kind == AssetKind.Unknown && path is null)
            {
                kind = DetectFromContent(wad, chunk);
            }

            var classification = ChampionContentClassifier.Analyze(path, kind);
            chunks.Add(new ChunkInfo(
                chunk.PathHash,
                path,
                kind,
                classification.Champion,
                classification.Tags,
                chunk.CompressedSize,
                chunk.UncompressedSize,
                chunk.Compression.ToString(),
                chunk.IsDuplicated));
        }

        return chunks
            .OrderBy(chunk => chunk.ResolvedPath is null)
            .ThenBy(chunk => chunk.PathDisplay, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public async Task ExportChunkAsync(
        string archivePath,
        ulong pathHash,
        string outputPath,
        CancellationToken cancellationToken = default)
    {
        using var wad = new WadFile(archivePath);
        if (!wad.Chunks.TryGetValue(pathHash, out var chunk))
        {
            throw new InvalidOperationException($"Chunk 0x{pathHash:x16} is no longer present in the archive.");
        }

        await using var source = wad.OpenChunk(chunk);
        await using var destination = new FileStream(
            outputPath,
            FileMode.Create,
            FileAccess.Write,
            FileShare.None,
            81920,
            useAsync: true);
        await source.CopyToAsync(destination, cancellationToken);
    }

    private static AssetKind DetectFromContent(WadFile wad, WadChunk chunk)
    {
        try
        {
            using var stream = wad.OpenChunk(chunk);
            Span<byte> header = stackalloc byte[16];
            var bytesRead = stream.Read(header);
            return LeagueAssetDetector.FromHeader(header[..bytesRead]);
        }
        catch
        {
            // A type hint should never make an otherwise browsable archive fail to open.
            return AssetKind.Unknown;
        }
    }
}
