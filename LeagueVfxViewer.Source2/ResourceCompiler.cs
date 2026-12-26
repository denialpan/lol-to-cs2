using System.Diagnostics;
using System.Text.RegularExpressions;

namespace LeagueVfxViewer.Source2;

/// <summary>Compile the files of one exported CS2 effect in dependency order.</summary>
public sealed class ResourceCompiler
{
    private readonly string _source;
    private readonly string _game;
    private readonly string _output;
    public string Executable { get; }

    private ResourceCompiler(string source, string output, string game, string executable)
    {
        _source = source;
        _output = output;
        _game = game;
        Executable = executable;
    }

    // Standalone Workshop Tools projects use content/<mod> and game/<mod>.
    public static ResourceCompiler ForProject(string gameDirectory, string executable)
    {
        var mod = new DirectoryInfo(gameDirectory);
        if (mod.Parent?.Name != "game" || mod.Parent.Parent == null ||
            !File.Exists(Path.Combine(mod.FullName, "gameinfo.gi")) || !File.Exists(executable))
            throw new ArgumentException("Expected game/<mod>/gameinfo.gi and resourcecompiler.exe.");
        var source = Path.Combine(mod.Parent.Parent.FullName, "content", mod.Name);
        return new(source, mod.FullName, mod.FullName, Path.GetFullPath(executable));
    }

    public static ResourceCompiler? Find(string addonPath, string? executable = null)
    {
        if (string.IsNullOrWhiteSpace(addonPath)) return null;
        var addon = new DirectoryInfo(Path.TrimEndingDirectorySeparator(addonPath));
        if (addon.Parent?.Name.Equals("csgo_addons", StringComparison.OrdinalIgnoreCase) != true ||
            addon.Parent.Parent is not { Parent: { } install } content ||
            !content.Name.Equals("content", StringComparison.OrdinalIgnoreCase)) return null;
        var game = Path.Combine(install.FullName, "game");
        executable ??= Path.Combine(game, "bin", "win64", "resourcecompiler.exe");
        return File.Exists(executable) && File.Exists(Path.Combine(game, "csgo", "gameinfo.gi"))
            ? new ResourceCompiler(addon.FullName, Path.Combine(game, "csgo_addons", addon.Name),
                Path.Combine(game, "csgo"), executable) : null;
    }

    public async Task<int> CompileAsync(string effect, IProgress<string>? progress = null)
    {
        if (!Regex.IsMatch(effect, @"\Afx_[a-z0-9_]*\z")) throw new ArgumentException("Invalid export folder.");
        var materials = Path.Combine("materials", "particle", "league", effect);
        var particles = Path.Combine("particles", "league", effect);
        // A successful parent compile does not guarantee that its referenced files exist.
        var main = Path.Combine(_source, particles, "main.vpcf");
        // Event-driven layers are dependencies of their emitter, not main.
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var layers = new List<string>();
        void Visit(string parent)
        {
            foreach (var file in References(parent, $"particles/league/{effect}/", "layer_", ".vpcf"))
            {
                if (!visited.Add(file)) continue;
                Visit(file);
                layers.Add(file);
            }
        }
        Visit(main);
        var models = layers.SelectMany(layer => References(layer, $"models/league/{effect}/", "scb_", ".vmdl")).Distinct().ToArray();
        var surfaces = models.SelectMany(model => References(model, $"materials/particle/league/{effect}/", "scb_", ".vmat")).Distinct().ToArray();
        foreach (var model in models)
            if (!References(model, $"models/league/{effect}/", "scb_", ".dmx").Any())
                throw new IOException($"Missing mesh input for {model}");
        foreach (var surface in surfaces)
            if (References(surface, $"materials/particle/league/{effect}/", "scb_", ".png").Count() < 2)
                throw new IOException($"Missing model textures for {surface}");
        var textures = layers.SelectMany(layer => References(layer, $"materials/particle/league/{effect}/", "sprite_", ".vtex"))
            .Distinct().ToArray();
        foreach (var texture in textures)
        {
            var input = Path.ChangeExtension(texture, File.ReadAllText(texture).Contains(".mks\"") ? ".mks" : ".png");
            if (!File.Exists(input)) throw new IOException($"Missing texture input: {input}");
            if (!input.EndsWith(".mks")) continue;
            var frames = File.ReadLines(input).Where(line => line.StartsWith("frame ")).ToArray();
            if (frames.Length == 0) throw new IOException($"Empty animation sheet: {input}");
            foreach (var frame in frames)
            {
                var parts = frame.Split(' ', StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 3 || !File.Exists(Path.Combine(_source, materials, parts[1])))
                    throw new IOException($"Missing animation frame in {input}: {frame}");
            }
        }
        var total = 0;
        if (textures.Length > 0)
            total += await CompileGroup(materials, textures, "textures", progress);
        if (surfaces.Length > 0)
            total += await CompileGroup(materials, surfaces, "model materials", progress);
        if (models.Length > 0)
            total += await CompileGroup(Path.Combine("models", "league", effect), models, "models", progress);
        total += await CompileGroup(particles, layers.ToArray(), "layers", progress);
        return total + await CompileGroup(particles, [main], "parent", progress);
    }


    private IEnumerable<string> References(string file, string folder, string prefix, string extension)
    {
        var pattern = Regex.Escape(folder + prefix) + @"[a-z0-9_]+" + Regex.Escape(extension);
        foreach (Match match in Regex.Matches(File.ReadAllText(file), pattern))
        {
            var path = Path.Combine(_source, match.Value);
            if (!File.Exists(path)) throw new IOException($"Missing export dependency: {match.Value}");
            yield return path;
        }
    }

    public async Task<string> CompileSoundAsync(string relativePath, IProgress<string>? progress = null)
    {
        relativePath = relativePath.Replace('\\', '/');
        if (!Regex.IsMatch(relativePath, @"\Asounds/league/[a-z0-9_]+/[a-z0-9_]+\.wav\z"))
            throw new ArgumentException("Invalid sound export path.");
        var input = Path.Combine(_source, relativePath);
        if (!File.Exists(input) || new FileInfo(input).Length <= 44)
            throw new IOException($"Missing or empty WAV input: {input}");
        await CompileGroup(Path.GetDirectoryName(relativePath)!, [input], "sound", progress, ".vsnd_c");
        return Path.ChangeExtension(Path.Combine(_output, relativePath), ".vsnd_c");
    }

    private async Task<int> CompileGroup(string folder, string[] inputs, string label, IProgress<string>? progress,
        string? outputExtension = null)
    {
        if (inputs.Length == 0) throw new IOException($"Missing {label} in {folder}.");
        progress?.Report($"Compiling {label} ({inputs.Length})…");
        var list = Path.GetTempFileName();
        try
        {
            await File.WriteAllLinesAsync(list, inputs);
            await RunCompiler(list, label);
        }
        finally { File.Delete(list); }
        foreach (var input in inputs)
        {
            var filename = outputExtension == null ? Path.GetFileName(input) + "_c" : Path.ChangeExtension(Path.GetFileName(input), outputExtension);
            var output = new FileInfo(Path.Combine(_output, folder, filename));
            if (!output.Exists || output.Length == 0 || output.LastWriteTimeUtc < File.GetLastWriteTimeUtc(input))
                throw new IOException($"Missing or stale compiler output: {output.FullName}");
        }
        return inputs.Length;
    }

    private async Task RunCompiler(string list, string label)
    {
        var start = new ProcessStartInfo(Executable)
        {
            UseShellExecute = false, CreateNoWindow = true,
            RedirectStandardOutput = true, RedirectStandardError = true,
            ArgumentList = { "-game", _game, "-filelist", list, "-nop4", "-f" }
        };
        using var process = Process.Start(start) ?? throw new IOException("Cannot start resourcecompiler.exe.");
        var stdout = process.StandardOutput.ReadToEndAsync();
        var stderr = process.StandardError.ReadToEndAsync();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        try { await process.WaitForExitAsync(timeout.Token); }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw new IOException($"Timed out compiling {label}.");
        }
        var log = await stdout + "\n" + await stderr;
        if (process.ExitCode != 0 || Regex.IsMatch(log, @"(?i)\b[1-9]\d* failed\b|\berror:"))
        {
            var error = log.Split('\n').FirstOrDefault(line => line.Contains("error:", StringComparison.OrdinalIgnoreCase));
            throw new IOException($"Failed compiling {label}. {error ?? string.Join(" ", log.Trim().Split('\n').TakeLast(8))}");
        }
    }
}
