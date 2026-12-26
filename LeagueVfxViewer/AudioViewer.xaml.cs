using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using LeagueVfxViewer.Models;
using LeagueVfxViewer.Services;
using LeagueVfxViewer.Source2;
using Microsoft.Win32;

namespace LeagueVfxViewer;

public partial class AudioViewer : UserControl
{
    private readonly WadHashResolver _resolver;
    private AudioCatalog? _catalog;
    private List<AudioClip> _clips = [];
    private CancellationTokenSource? _work;
    private string? _restoreClip;
    private AudioFilter? _restoreFilters;
    private bool _settingFilters;
    private byte[]? _wave;
    private AudioPreviewPlayer? _player;
    private ResourceCompiler? _compiler;
    private string DestinationPath => Destination.SelectedItem as string ?? "";
    private string? RelativePath => Clips.SelectedItem is AudioClip clip && Archives.SelectedItem is ArchiveInfo archive
        ? clip.SourcePath(archive.Name) : null;
    internal bool IsExporting { get; private set; }
    internal event Action<bool>? BusyChanged;

    public AudioViewer(ArchiveInfo[] archives, string? champion, WadHashResolver resolver, ViewerPreferences prefs)
    {
        _resolver = resolver;
        InitializeComponent();
        AutoPlay.IsChecked = prefs.AudioAutoPlay;
        Loop.IsChecked = prefs.AudioLoop;
        Volume.Value = Math.Clamp(prefs.AudioVolume, 0, 100);
        Unloaded += (_, _) => ReleasePlayer();
        var history = SelectionHistory.Current;
        history.Attach(Archives, "audio-archives", a => ((ArchiveInfo)a).RelativePath, a => ((ArchiveInfo)a).LibraryLabel);
        var destination = prefs.AudioDestination ?? prefs.Addon;
        Destination.ItemsSource = history.Get("addons").Prepend(destination ?? "").Where(Directory.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase).Take(5).ToArray();
        if (Destination.Items.Count > 0) Destination.SelectedIndex = 0;
        var saved = archives.FirstOrDefault(a => a.RelativePath == prefs.AudioArchive);
        if (saved != null)
        {
            _restoreClip = prefs.AudioClip;
            _restoreFilters = prefs.AudioFilters;
            Search.Text = prefs.AudioSearch ?? "";
        }
        Archives.ItemsSource = archives;
        Archives.SelectedItem = saved ?? archives.FirstOrDefault(a => a.Name.Equals($"{champion}.wad.client", StringComparison.OrdinalIgnoreCase))
            ?? archives.FirstOrDefault(a => a.ChampionName != null) ?? archives.FirstOrDefault();
    }

    internal void CapturePreferences(ViewerPreferences prefs)
    {
        prefs.AudioArchive = (Archives.SelectedItem as ArchiveInfo)?.RelativePath;
        prefs.AudioClip = (Clips.SelectedItem as AudioClip)?.Key ?? _restoreClip;
        prefs.AudioSearch = Search.Text;
        prefs.AudioFilters = _restoreFilters ?? CurrentFilter();
        prefs.AudioAutoPlay = AutoPlay.IsChecked == true;
        prefs.AudioLoop = Loop.IsChecked == true;
        prefs.AudioVolume = (int)Volume.Value;
        prefs.AudioDestination = DestinationPath;
    }

    internal void Shutdown()
    {
        _work?.Cancel();
        ResetPlayer();
        ReleasePlayer();
    }

    private void ReleasePlayer()
    {
        _player?.Dispose();
        _player = null;
    }

    private void ResetPlayer()
    {
        _player?.Stop();
        _wave = null;
        PlayButton.IsEnabled = StopButton.IsEnabled = false;
        Waveform.Data = null;
        UpdateExport();
    }

    private void ActivityState(bool active)
    {
        Activity.IsIndeterminate = active;
        Activity.Visibility = active ? Visibility.Visible : Visibility.Collapsed;
    }

    private async void ArchiveChanged(object sender, SelectionChangedEventArgs args)
    {
        _work?.Cancel();
        if (args.RemovedItems.Count > 0)
        {
            _restoreClip = null;
            _restoreFilters = null;
        }
        Filters.IsEnabled = false;
        _clips = [];
        Clips.ItemsSource = null;
        if (Archives.SelectedItem is not ArchiveInfo archive) return;
        using var work = new CancellationTokenSource();
        _work = work;
        var catalog = _catalog = new AudioCatalog(archive.FullPath, _resolver);
        Count.Text = "Scanning…";
        Status.Text = $"Reading sound banks and matching events in {archive.LibraryLabel}…";
        ActivityState(true);
        try
        {
            var clips = await Task.Run(() => catalog.Scan(work.Token), work.Token);
            if (work.IsCancellationRequested) return;
            _clips = clips;
            PopulateFilters(_restoreFilters ?? new());
            _restoreFilters = null;
            ApplyFilter();
            if (_restoreClip != null && Clips.Items.Cast<AudioClip>().FirstOrDefault(c => c.Key == _restoreClip) is {} clip)
            {
                Clips.SelectedItem = clip;
                Clips.ScrollIntoView(clip);
            }
            _restoreClip = null;
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!work.IsCancellationRequested) { Count.Text = "Scan failed"; Status.Text = ex.Message; }
        }
        finally { Finish(work); }
    }

    private void Finish(CancellationTokenSource work)
    {
        if (_work != work) return;
        _work = null;
        ActivityState(false);
    }

    private AudioFilter CurrentFilter()
    {
        static string? Choice(ComboBox box) => box.SelectedIndex > 0 ? box.SelectedItem as string : null;
        return new(Choice(Skin), Choice(Ability), Choice(Scenario), Choice(CharacterAction), Choice(Voice), Choice(Mapping));
    }

    private void PopulateFilters(AudioFilter saved)
    {
        static void Set(ComboBox box, IEnumerable<string> values, string? selected)
        {
            var choices = values.Distinct().Prepend("All").ToArray();
            box.ItemsSource = choices;
            box.SelectedIndex = Math.Max(0, Array.IndexOf(choices, selected));
            box.IsEnabled = choices.Length > 1;
        }
        _settingFilters = true;
        var events = _clips.SelectMany(c => c.Events).DistinctBy(e => e.Name).ToArray();
        Set(Skin, _clips.Select(c => c.Skin).Distinct().OrderBy(s => s == "Base" ? 0 :
            s.StartsWith("Skin ") && int.TryParse(s.AsSpan(5), out var n) ? n : int.MaxValue), saved.Skin);
        string[] slots = ["Passive", "Q", "W", "E", "R", "Basic Attack"];
        Set(Ability, slots.Intersect(events.SelectMany(e => e.Abilities)), saved.Ability);
        Set(Scenario, events.SelectMany(e => e.Scenarios).Order(), saved.Scenario);
        Set(CharacterAction, events.SelectMany(e => e.Actions).Order(), saved.Action);
        Set(Voice, events.SelectMany(e => e.Voices).Order(), saved.Voice);
        Set(Mapping, ["Mapped", "Unmapped"], saved.Mapping);
        _settingFilters = false;
        Filters.IsEnabled = _clips.Count > 0;
    }

    private void ClearFilters(object sender, RoutedEventArgs args)
    {
        _settingFilters = true;
        _restoreFilters = null;
        Search.Clear();
        foreach (var box in new[] { Skin, Ability, Scenario, CharacterAction, Voice, Mapping })
            if (box.Items.Count > 0) box.SelectedIndex = 0;
        _settingFilters = false;
        if (_clips.Count > 0) ApplyFilter();
    }

    private void Filter(object sender, RoutedEventArgs args)
    {
        if (_settingFilters || _clips.Count == 0) return;
        if (Mapping.SelectedItem as string == "Unmapped")
        {
            _settingFilters = true;
            if (sender == Mapping)
                foreach (var box in new[] { Ability, Scenario, CharacterAction, Voice }) box.SelectedIndex = 0;
            else if (sender != Skin && sender != Search) Mapping.SelectedIndex = 0;
            _settingFilters = false;
        }
        ApplyFilter();
    }

    private void ApplyFilter()
    {
        var terms = Search.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var filter = CurrentFilter();
        var results = _clips.Where(c => filter.Matches(c, terms)).ToArray();
        Clips.ItemsSource = results;
        Count.Text = $"{results.Length:N0} / {_clips.Count:N0} clips · {results.Count(c => c.Events.Length > 0):N0} mapped" +
            (_catalog?.Skipped > 0 ? $" · {_catalog.Skipped} unreadable entries" : "");
        if (Clips.SelectedItem == null)
            Status.Text = _clips.Count == 0 ? "No playable audio found. Try a base or localized champion archive." :
                results.Length == 0 ? "No matching clips." : "Select a clip to preview or export.";
    }

    private void ClipChanged(object sender, SelectionChangedEventArgs args) => LoadClip(_restoreClip == null);

    private async void LoadClip(bool autoPlay)
    {
        _work?.Cancel();
        ResetPlayer();
        EventNames.Visibility = Clips.SelectedItem == null ? Visibility.Collapsed : Visibility.Visible;
        if (Clips.SelectedItem is not AudioClip clip || _catalog is not {} catalog)
        {
            Title.Text = "Select a sound";
            Details.Text = "";
            return;
        }
        using var work = new CancellationTokenSource();
        _work = work;
        Title.Text = clip.Label;
        Details.Text = clip.Details;
        Status.Text = $"Decoding {clip.Name}…";
        ActivityState(true);
        try
        {
            var wave = await Task.Run(() => AudioDecoder.DecodeAsync(clip, catalog.Read(clip, work.Token), work.Token), work.Token);
            if (work.IsCancellationRequested) return;
            var duration = AudioDecoder.ValidateWave(wave);
            Waveform.Data = DrawWave(wave);
            _wave = wave;
            PlayButton.IsEnabled = StopButton.IsEnabled = true;
            Details.Text += $"   ·   {duration.TotalSeconds:0.###} s" + (clip.Channels > 2 ? "   ·   Stereo downmix" : "");
            UpdateExport();
            Status.Text = "Ready to play or export.";
            if (autoPlay && IsVisible && AutoPlay.IsChecked == true) StartPlayback();
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!work.IsCancellationRequested) Status.Text = $"Preview unavailable. {ex.Message}";
        }
        finally { Finish(work); }
    }

    private static Geometry DrawWave(byte[] wave)
    {
        var samples = System.Runtime.InteropServices.MemoryMarshal.Cast<byte, short>(AudioDecoder.Samples(wave));
        var geometry = new StreamGeometry();
        using var drawing = geometry.Open();
        const int columns = 512;
        for (int x = 0; x < columns; x++)
        {
            int peak = 0;
            int end = (int)((long)(x + 1) * samples.Length / columns);
            for (int i = (int)((long)x * samples.Length / columns); i < end; i++)
                peak = Math.Max(peak, Math.Abs((int)samples[i]));
            var height = Math.Max(.5, peak / 640.0);
            drawing.BeginFigure(new Point(x, -height), true, true);
            drawing.LineTo(new Point(x + .9, -height), false, false);
            drawing.LineTo(new Point(x + .9, height), false, false);
            drawing.LineTo(new Point(x, height), false, false);
        }
        return geometry;
    }

    private void StartPlayback()
    {
        if (_wave == null) return;
        try
        {
            _player ??= new AudioPreviewPlayer();
            _player.Play(_wave, Loop.IsChecked == true, Volume.Value / 100);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { Status.Text = $"Playback failed. {ex.Message}"; }
    }

    private void VolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> args)
    {
        try { _player?.SetVolume(args.NewValue / 100); }
        catch (System.Runtime.InteropServices.COMException ex) { Status.Text = $"Volume adjustment failed. {ex.Message}"; }
    }

    private void Play(object sender, RoutedEventArgs args) => StartPlayback();
    private void Stop(object sender, RoutedEventArgs args) => _player?.Stop();

    private void Browse(object sender, RoutedEventArgs args)
    {
        var picker = new OpenFolderDialog { Title = @"Select content\csgo_addons\your_addon" };
        if (picker.ShowDialog(Window.GetWindow(this)) != true) return;
        SelectionHistory.Current.Remember("addons", picker.FolderName);
        Destination.ItemsSource = SelectionHistory.Current.Get("addons").Where(Directory.Exists).ToArray();
        Destination.SelectedIndex = 0;
    }

    private void DestinationChanged(object sender, SelectionChangedEventArgs args)
    {
        if (Destination.IsDropDownOpen || Destination.IsKeyboardFocusWithin)
            SelectionHistory.Current.Remember("addons", DestinationPath);
        UpdateExport();
    }

    private void UpdateExport()
    {
        SaveButton.IsEnabled = CompileButton.IsEnabled = false;
        _compiler = null;
        try
        {
            ParticleExport.ValidateOptions(1, 1, DestinationPath);
            if (Path.GetFileName(Path.TrimEndingDirectorySeparator(DestinationPath)).Equals("sounds", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Choose the addon root above the sounds folder.");
            _compiler = ResourceCompiler.Find(DestinationPath);
            CompileButton.ToolTip = _compiler?.Executable ?? "Select an installed CS2 content addon with Workshop Tools.";
            var path = RelativePath;
            Output.Text = path == null ? "Select a clip to see its output path." : path +
                (File.Exists(Path.Combine(DestinationPath, path)) ? " (will replace existing WAV)" : "");
            SaveButton.IsEnabled = _wave != null && path != null && Directory.Exists(DestinationPath);
            CompileButton.IsEnabled = SaveButton.IsEnabled && _compiler != null;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            Output.Text = ex.Message;
        }
    }

    private void SetBusy(bool busy)
    {
        IsExporting = busy;
        Browser.IsEnabled = Options.IsEnabled = !busy;
        ActivityState(busy);
        BusyChanged?.Invoke(busy);
    }

    private async void Export(object sender, RoutedEventArgs args)
    {
        if (IsExporting || _wave is not {} wave || RelativePath is not {} path) return;
        var compiler = sender == CompileButton ? _compiler : null;
        var destination = DestinationPath;
        SetBusy(true);
        bool saved = false, finished = false;
        Status.Text = "Writing PCM WAV…";
        try
        {
            var source = await Task.Run(() => AudioDecoder.Save(destination, path, wave));
            saved = true;
            if (compiler == null) Status.Text = $"WAV exported to {source}";
            else
            {
                Status.Text = "WAV saved. Starting the Source 2 compiler…";
                var progress = new Progress<string>(message => { if (!finished) Status.Text = message; });
                var output = await compiler.CompileSoundAsync(path, progress);
                Status.Text = $"Compiled and verified {output}";
            }
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Status.Text = (saved ? "WAV saved. Compilation failed. " : "Export failed. ") + ex.Message;
        }
        finally { finished = true; SetBusy(false); UpdateExport(); }
    }
}
