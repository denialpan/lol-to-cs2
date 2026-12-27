using System.IO;
using System.Text.Json;
using LeagueVfxViewer.Models;
using LeagueVfxViewer.Source2;

namespace LeagueVfxViewer.Services;

// Owned by the window. Tabs are created lazily, so an unopened tab keeps its saved values.
public sealed class ViewerPreferences
{
    public string? Install { get; set; }
    public bool LibraryOpen { get; set; }
    public bool ParticleTab { get; set; }
    public bool AudioTab { get; set; }
    public string? AudioArchive { get; set; }
    public string? AudioClip { get; set; }
    public string? AudioSearch { get; set; }
    public AudioFilter? AudioFilters { get; set; }
    public string? AudioDestination { get; set; }
    public bool AudioAutoPlay { get; set; } = true;
    public bool AudioLoop { get; set; }
    public int AudioVolume { get; set; } = 100;
    public string? Champion { get; set; }
    public bool WithParticlesOnly { get; set; }
    public int ModelSpeed { get; set; } = 2;
    public ulong? Animation { get; set; }
    public uint? ModelEffect { get; set; }
    public string? Bone { get; set; }
    public string? Archive { get; set; }
    public string? Search { get; set; }
    public uint? SystemId { get; set; }
    public string[]? LayerPath { get; set; }
    public bool ParentsOnly { get; set; }
    public bool PlayChildren { get; set; } = true;
    public bool Repeat { get; set; }
    public int ParticleSpeed { get; set; } = 2;
    public TrailPath TrailMotion { get; set; }
    public TrailForwardAxis TrailAxis { get; set; }
    public int TrailSpeed { get; set; } = 180;
    public int TrailRadius { get; set; } = 200;
    public bool PlayParticleSound { get; set; }
    public int? ParticleVolume { get; set; }
    public Dictionary<string, ParticleSoundChoice>? ParticleSounds { get; set; }
    public bool ExportOpen { get; set; } = true;
    public bool Approximate { get; set; }
    public bool ExportChildren { get; set; } = true;
    public bool ExportTrailMotion { get; set; }
    public TrailBlendMode TrailBlend { get; set; }
    public TrailOrientation RibbonOrientation { get; set; }
    public bool NarrowTrailTurns { get; set; }
    public bool Textures { get; set; } = true;
    public bool Models { get; set; }
    public bool Blend { get; set; } = true;
    public float Scale { get; set; } = 1;
    public float Duration { get; set; } = 1;
    public bool? QueueTab { get; set; }
    public string? Addon { get; set; }
    public string? ExportFile { get; set; }
    public string? QueueSelection { get; set; }

    private static readonly string DefaultPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "LeagueVfxViewer", "preferences.json");

    public static ViewerPreferences Load(string? path = null)
    {
        try
        {
            path ??= DefaultPath;
            if (!File.Exists(path)) return new();
            var prefs = JsonSerializer.Deserialize<ViewerPreferences>(File.ReadAllText(path)) ?? new();
            if (prefs.ModelSpeed is < 0 or > 3) prefs.ModelSpeed = 2;
            if (prefs.ParticleSpeed is < 0 or > 3) prefs.ParticleSpeed = 2;
            if (!Enum.IsDefined(prefs.TrailMotion)) prefs.TrailMotion = TrailPath.Stationary;
            if (!Enum.IsDefined(prefs.TrailAxis)) prefs.TrailAxis = TrailForwardAxis.Auto;
            if (!Enum.IsDefined(prefs.TrailBlend)) prefs.TrailBlend = TrailBlendMode.Original;
            if (!Enum.IsDefined(prefs.RibbonOrientation)) prefs.RibbonOrientation = TrailOrientation.Original;
            if (prefs.TrailSpeed is < 15 or > 720) prefs.TrailSpeed = 180;
            if (prefs.TrailRadius is < 10 or > 1000) prefs.TrailRadius = 200;
            if (prefs.Scale is <= 0 or > 100) prefs.Scale = 1;
            if (prefs.Duration is < .25f or > 4) prefs.Duration = 1;
            if (!Directory.Exists(prefs.Install)) prefs.Install = null;
            return prefs;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException) { return new(); }
    }

    public void Save(string? path = null)
    {
        path ??= DefaultPath;
        var temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(this));
                File.Move(temp, path, true);
            }
            finally { File.Delete(temp); }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // A read-only profile must not prevent the window from closing.
        }
    }
}
