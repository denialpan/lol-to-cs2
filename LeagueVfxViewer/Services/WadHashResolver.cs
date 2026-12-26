using System.Globalization;
using System.IO;
using System.Net.Http;

namespace LeagueVfxViewer.Services;

public sealed class WadHashResolver
{
    public const string SourceUrl = "https://raw.communitydragon.org/data/hashes/lol/hashes.game.txt";

    private IReadOnlyDictionary<ulong, string> _paths = new Dictionary<ulong, string>();
    private readonly HttpClient _httpClient = new() { Timeout = TimeSpan.FromMinutes(10) };
    private readonly string _cacheFile;

    public WadHashResolver()
    {
        _cacheFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "LeagueVfxViewer",
            "hashes.game.txt");
    }

    public int Count => _paths.Count;
    public string CacheFile => _cacheFile;

    public bool TryResolve(ulong pathHash, out string? path) =>
        _paths.TryGetValue(pathHash, out path);

    public async Task<int> LoadCachedAsync(CancellationToken cancellationToken = default)
    {
        var source = FindExistingHashTable();
        if (source is null)
        {
            return 0;
        }

        return await LoadAsync([source], cancellationToken);
    }

    public Task<int> LoadAsync(string file, CancellationToken cancellationToken = default) =>
        LoadAsync([file], cancellationToken);

    public async Task<int> SyncAsync(CancellationToken cancellationToken = default)
    {
        var directory = Path.GetDirectoryName(_cacheFile)!;
        Directory.CreateDirectory(directory);
        var temporaryFile = Path.Combine(directory, $"hashes.game.{Guid.NewGuid():N}.tmp");

        try
        {
            using var response = await _httpClient.GetAsync(
                SourceUrl,
                HttpCompletionOption.ResponseHeadersRead,
                cancellationToken);
            response.EnsureSuccessStatusCode();

            await using (var source = await response.Content.ReadAsStreamAsync(cancellationToken))
            await using (var destination = new FileStream(
                temporaryFile,
                FileMode.CreateNew,
                FileAccess.Write,
                FileShare.None,
                1024 * 128,
                useAsync: true))
            {
                await source.CopyToAsync(destination, cancellationToken);
            }

            var loaded = await LoadAsync([temporaryFile], cancellationToken);
            if (loaded == 0)
            {
                throw new InvalidDataException("The downloaded hash table did not contain any valid entries.");
            }

            File.Move(temporaryFile, _cacheFile, overwrite: true);
            return loaded;
        }
        finally
        {
            if (File.Exists(temporaryFile))
            {
                File.Delete(temporaryFile);
            }
        }
    }

    private async Task<int> LoadAsync(
        IReadOnlyList<string> files,
        CancellationToken cancellationToken)
    {
        var paths = await Task.Run(() =>
        {
            var loadedPaths = new Dictionary<ulong, string>();
            foreach (var file in files)
            {
                foreach (var line in File.ReadLines(file))
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var separator = line.IndexOf(' ');
                    if (separator <= 0 || separator == line.Length - 1)
                    {
                        continue;
                    }

                    var hashText = line.AsSpan(0, separator);
                    var path = line[(separator + 1)..].Trim();
                    if (ulong.TryParse(hashText, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var hash) &&
                        path.Length > 0)
                    {
                        loadedPaths[hash] = path.Replace('\\', '/');
                    }
                }
            }

            return loadedPaths;
        }, cancellationToken);

        _paths = paths;
        return _paths.Count;
    }

    private string? FindExistingHashTable()
    {
        if (File.Exists(_cacheFile))
        {
            return _cacheFile;
        }

        var legacyFile = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            "LeagueToolkit",
            "wad_hashtables",
            "hashes.game.txt");
        return File.Exists(legacyFile) ? legacyFile : null;
    }
}
