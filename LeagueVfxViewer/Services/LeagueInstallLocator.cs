using System.IO;
using System.Text.Json;

namespace LeagueVfxViewer.Services;

public static class LeagueInstallLocator
{
    private const string RiotInstallsFile = @"C:\ProgramData\Riot Games\RiotClientInstalls.json";

    public static string? FindLeagueInstall()
    {
        foreach (var candidate in GetCandidates())
        {
            try
            {
                var normalized = NormalizeInstallRoot(candidate);
                if (normalized is not null)
                {
                    return normalized;
                }
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
            {
                // A stale Riot registration should not prevent manual install selection.
            }
        }

        return null;
    }

    public static string? NormalizeInstallRoot(string? selectedPath)
    {
        if (string.IsNullOrWhiteSpace(selectedPath))
        {
            return null;
        }

        var path = Path.GetFullPath(selectedPath.Trim().Trim('"'));
        if (Directory.Exists(Path.Combine(path, "DATA", "FINAL")) &&
            string.Equals(Path.GetFileName(path), "Game", StringComparison.OrdinalIgnoreCase))
        {
            path = Directory.GetParent(path)?.FullName ?? path;
        }

        return Directory.Exists(GetFinalDirectory(path)) ? path : null;
    }

    public static string GetFinalDirectory(string installRoot) =>
        Path.Combine(installRoot, "Game", "DATA", "FINAL");

    private static IEnumerable<string> GetCandidates()
    {
        foreach (var registeredPath in ReadRegisteredInstalls())
        {
            yield return registeredPath;
        }

        foreach (var drive in DriveInfo.GetDrives().Where(drive => drive.DriveType == DriveType.Fixed))
        {
            yield return Path.Combine(drive.RootDirectory.FullName, "Riot Games", "League of Legends");
            yield return Path.Combine(drive.RootDirectory.FullName, "Program Files", "Riot Games", "League of Legends");
        }
    }

    private static IReadOnlyList<string> ReadRegisteredInstalls()
    {
        var paths = new List<string>();
        if (!File.Exists(RiotInstallsFile))
        {
            return paths;
        }

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(RiotInstallsFile));
            if (!document.RootElement.TryGetProperty("associated_client", out var installs))
            {
                return paths;
            }

            foreach (var install in installs.EnumerateObject())
            {
                paths.Add(install.Name.Replace('/', Path.DirectorySeparatorChar));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            // Fall through to the common install locations when registration is unavailable.
        }

        return paths;
    }
}
