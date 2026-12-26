using System.IO;
using System.Windows;
using LeagueVfxViewer.Models;
using LeagueVfxViewer.Services;
using Microsoft.Win32;

namespace LeagueVfxViewer;

public partial class MainWindow : Window
{
    private readonly WadHashResolver _hashResolver = new();
    private readonly LeagueContentService _contentService;
    private readonly AssetPreviewService _previewService;
    private readonly CancellationTokenSource _lifetime = new();
    private ArchiveInfo[] _archives = [];
    private string? _champion;
    private ModelViewer? _models;
    private ParticleViewer? _particles;
    private AudioViewer? _audio;
    private string? _libraryStatus;

    private readonly ViewerPreferences _preferences;
    private readonly string? _preferencesPath;

    public MainWindow() : this(null) { }

    public MainWindow(string? preferencesPath)
    {
        _preferencesPath = preferencesPath;
        _preferences = ViewerPreferences.Load(preferencesPath);
        _contentService = new LeagueContentService(_hashResolver);
        _previewService = new AssetPreviewService(_hashResolver);
        InitializeComponent();
        Settings.IsChecked = _preferences.LibraryOpen;
        Viewers.SelectedIndex = _preferences.AudioTab ? 2 : _preferences.ParticleTab ? 1 : 0;
    }

    private async void Window_Loaded(object sender, RoutedEventArgs e)
    {
        InstallPathTextBox.Text = LeagueInstallLocator.NormalizeInstallRoot(_preferences.Install)
            ?? LeagueInstallLocator.FindLeagueInstall() ?? "";
        await LoadLibraryAsync();
    }

    private async void BrowseInstall_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog
        {
            Title = "Choose the League of Legends install folder",
            InitialDirectory = Directory.Exists(InstallPathTextBox.Text)
                ? InstallPathTextBox.Text : Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles)
        };
        if (dialog.ShowDialog(this) != true) return;
        if (LeagueInstallLocator.NormalizeInstallRoot(dialog.FolderName) is not { } install)
        {
            StatusText.Text = "Choose the League of Legends folder or its Game folder.";
            return;
        }
        InstallPathTextBox.Text = install;
        await LoadLibraryAsync();
    }

    private async void Scan_Click(object sender, RoutedEventArgs e) => await LoadLibraryAsync();
    private async void SyncNames_Click(object sender, RoutedEventArgs e) => await LoadLibraryAsync(true);

    private async Task LoadLibraryAsync(bool sync = false)
    {
        var token = _lifetime.Token;
        var previous = _models?.SelectedChampion ?? _particles?.SelectedChampion ?? _champion;
        LibraryActions.IsEnabled = Viewers.IsEnabled = false;
        Activity.Visibility = Visibility.Visible;
        try
        {
            var install = LeagueInstallLocator.NormalizeInstallRoot(InstallPathTextBox.Text);
            if (install == null && !sync)
            {
                Settings.IsChecked = true;
                StatusText.Text = "Choose your League installation using Browse to get started.";
                return;
            }
            string? warning = null;
            try
            {
                if (!sync && _hashResolver.Count == 0)
                {
                    StatusText.Text = "Loading asset names…";
                    await _hashResolver.LoadCachedAsync(token);
                }
                if (sync || _hashResolver.Count == 0)
                {
                    StatusText.Text = "Downloading asset names from CommunityDragon…";
                    await _hashResolver.SyncAsync(token);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                warning = $"Name sync failed. {ex.Message}";
                Settings.IsChecked = true;
            }
            token.ThrowIfCancellationRequested();
            if (install == null)
            {
                StatusText.Text = warning ?? "Names updated. Choose your League installation.";
                return;
            }
            StatusText.Text = "Finding champions and particle systems…";
            _archives = [];
            ReleaseViewers();
            var all = await Task.Run(() => _contentService.ScanArchives(install), token);
            token.ThrowIfCancellationRequested();
            _archives = all.Where(a => a.Error == null).ToArray();
            var champions = _archives.Select(a => a.ChampionName).OfType<string>()
                .Where(c => c.Length > 0).Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(c => c, StringComparer.OrdinalIgnoreCase).ToArray();
            _champion = champions.FirstOrDefault(c => c == previous)
                ?? SelectionHistory.Current.Matches("champions", champions, c => c).FirstOrDefault()
                ?? champions.FirstOrDefault();
            var unreadable = all.Count - _archives.Length;
            if (champions.Length == 0) Settings.IsChecked = true;
            StatusText.Text = (champions.Length > 0
                ? $"{champions.Length:N0} champions ready."
                : "No champions found. Check the installation folder and rescan.")
                + (unreadable > 0 ? $" {unreadable} files could not be read." : "")
                + (warning != null ? $" {warning}" : sync ? " Asset names updated." : "");
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (Exception ex)
        {
            Settings.IsChecked = true;
            StatusText.Text = $"Library load failed. {ex.Message}";
        }
        finally
        {
            Activity.Visibility = Visibility.Collapsed;
            LibraryActions.IsEnabled = true;
            ScanButton.IsEnabled = Directory.Exists(InstallPathTextBox.Text);
            Models.IsEnabled = _champion != null;
            if (_champion == null && !Audio.IsSelected) Particles.IsSelected = true;
            else if (Viewers.SelectedIndex < 0) Models.IsSelected = true;
            Viewers.IsEnabled = _archives.Length > 0;
            if (!token.IsCancellationRequested) ShowViewer();
        }
    }

    private void TabChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs args)
    {
        if (args.OriginalSource == Viewers && IsLoaded) ShowViewer();
    }

    private void ShowViewer()
    {
        if (!Viewers.IsEnabled) return;
        if (Models.IsSelected && _models == null)
        {
            _models = new ModelViewer(_archives, _contentService, _previewService, _particles?.SelectedChampion ?? _champion, _preferences);
            Models.Content = _models;
        }
        if (Particles.IsSelected && _particles == null)
        {
            var champion = _models?.SelectedChampion ?? _champion;
            var selected = _archives.FirstOrDefault(a => a.Name.Equals($"{champion}.wad.client", StringComparison.OrdinalIgnoreCase))
                ?? _archives.FirstOrDefault(a => a.ChampionName == champion);
            _particles = new ParticleViewer(_archives, selected, _hashResolver, _preferences);
            _particles.ExportBusyChanged += busy => SetOperation(Particles, Audio, busy);
            Particles.Content = _particles;
        }
        if (Audio.IsSelected && _audio == null)
        {
            _audio = new AudioViewer(_archives, _particles?.SelectedChampion ?? _models?.SelectedChampion ?? _champion,
                _hashResolver, _preferences);
            _audio.BusyChanged += busy => SetOperation(Audio, Particles, busy);
            Audio.Content = _audio;
        }
    }

    private void SetOperation(System.Windows.Controls.TabItem tab, System.Windows.Controls.TabItem other, bool busy)
    {
        LibraryActions.IsEnabled = other.IsEnabled = !busy;
        tab.Header = "_" + tab.Name + (busy ? " (busy)" : "");
        if (busy) _libraryStatus = StatusText.Text;
        StatusText.Text = busy ? $"Operation in progress. See {tab.Name} for details." : _libraryStatus ?? "";
    }

    private void ReleaseViewers()
    {
        _models?.CapturePreferences(_preferences);
        _particles?.CapturePreferences(_preferences);
        _audio?.CapturePreferences(_preferences);
        _audio?.Shutdown();
        Audio.Content = null;
        _audio = null;
        _models?.Shutdown();
        _particles?.Shutdown();
        Models.Content = ModelPlaceholder;
        Particles.Content = ParticlePlaceholder;
        _models = null;
        _particles = null;
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_particles?.IsExporting == true || _audio?.IsExporting == true)
        {
            e.Cancel = true;
            if (_audio?.IsExporting == true) Audio.IsSelected = true;
            else Particles.IsSelected = true;
            StatusText.Text = "Wait for the current operation to finish before closing.";
        }
        base.OnClosing(e);
    }

    protected override void OnClosed(EventArgs e)
    {
        _preferences.LibraryOpen = Settings.IsChecked == true;
        _preferences.ParticleTab = Particles.IsSelected;
        _preferences.AudioTab = Audio.IsSelected;
        _preferences.Install = InstallPathTextBox.Text;
        ReleaseViewers();
        _preferences.Save(_preferencesPath);
        _lifetime.Cancel();
        _lifetime.Dispose();
        base.OnClosed(e);
    }
}
