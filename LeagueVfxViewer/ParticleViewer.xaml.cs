using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LeagueVfxViewer.Models;
using LeagueVfxViewer.Services;

namespace LeagueVfxViewer;

public partial class ParticleViewer : UserControl
{
    private readonly WadHashResolver _resolver;
    private AssetPreviewService.ParticleCatalog? _catalog;
    private CancellationTokenSource? _scan, _load;
    private ParticleSystemDefinition? _playing;
    private bool _paused;
    private readonly ParticleExportPanel _export;
    internal string? SelectedChampion => (Archives.SelectedItem as ArchiveInfo)?.ChampionName;
    internal bool IsExporting { get; private set; }
    internal event Action<bool>? ExportBusyChanged;

    private ViewerPreferences? _restore;
    private QueuedSystem? _pendingPreview;
    private readonly List<QueuedSystem> _history = [];
    private int _historyIndex = -1;
    private int? _requestedIndex;

    internal void CapturePreferences(ViewerPreferences prefs)
    {
        prefs.Archive = (Archives.SelectedItem as ArchiveInfo)?.RelativePath;
        prefs.Search = Search.Text;
        prefs.ParentsOnly = Parents.IsChecked == true;
        prefs.PlayChildren = IncludeChildren.IsChecked == true;
        prefs.Repeat = Loop.IsChecked == true;
        prefs.ParticleSpeed = Speed.SelectedIndex;
        prefs.TrailMotion = (TrailPath)TrailMotion.SelectedItem;
        prefs.TrailAxis = (TrailForwardAxis)TrailAxis.SelectedItem;
        prefs.TrailSpeed = (int)TrailSpeed.Value;
        prefs.TrailRadius = (int)TrailRadius.Value;
        prefs.PlayParticleSound = PlaySound.IsChecked == true;
        prefs.ParticleVolume = (int)SoundVolume.Value;
        prefs.ParticleSounds = _soundChoices;
        prefs.ExportOpen = ExportToggle.IsChecked == true;
        _export.CapturePreferences(prefs);
        if (_restore != null && (Systems.SelectedItem is not ParticleEntry current || current.Id == _restore.SystemId)) return;
        prefs.SystemId = (Systems.SelectedItem as ParticleEntry)?.Id;
        var path = new Stack<string>();
        for (var node = Hierarchy.SelectedItem as TreeViewItem; node?.Parent is TreeViewItem parent; node = parent)
            path.Push($"{parent.Items.IndexOf(node)}:{node.Header}");
        prefs.LayerPath = path.ToArray();
    }

    public ParticleViewer(ArchiveInfo[] archives, ArchiveInfo? selected, WadHashResolver resolver,
        ViewerPreferences? preferences = null, ParticleExportQueue? queue = null)
    {
        _resolver = resolver;
        InitializeComponent();
        Controls.ParticleNameMenu.Attach(Systems);
        Controls.ParticleNameMenu.Attach(RecentSystems);
        InitializeSound(preferences);
        var saved = archives.FirstOrDefault(a => a.RelativePath == preferences?.Archive);
        if (saved != null)
        {
            _restore = preferences;
            selected = saved;
            Search.Text = preferences?.Search ?? "";
        }
        Parents.IsChecked = preferences?.ParentsOnly == true;
        IncludeChildren.IsChecked = preferences?.PlayChildren ?? true;
        Loop.IsChecked = preferences?.Repeat == true;
        Viewport.SetParticleReplay(Loop.IsChecked == true ? 5 : 0);
        ExportToggle.IsChecked = preferences?.ExportOpen ?? true;
        ExportGroup.Visibility = ExportToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        _export = new ParticleExportPanel(null, IncludeChildren.IsChecked == true, queue ?? new ParticleExportQueue(archives, resolver), preferences);
        ExportHost.Content = _export;
        _export.PreviewChanged += UpdatePreview;
        _export.QueuePreviewRequested += item => PreviewSystem(item);
        Viewport.HistoryRequested += NavigateHistory;
        _export.BusyChanged += busy =>
        {
            IsExporting = busy;
            Browser.IsEnabled = ExportToggle.IsEnabled = !busy;
            Source2Button.IsEnabled = !busy && _playing != null;
            ExportBusyChanged?.Invoke(busy);
        };
        Viewport.CenterParticleView();
        Speed.ItemsSource = new[] { "0.25x", "0.5x", "1x", "2x" };
        Speed.SelectedIndex = preferences?.ParticleSpeed ?? 2;
        TrailMotion.ItemsSource = Enum.GetValues<TrailPath>();
        TrailMotion.SelectedItem = preferences?.TrailMotion ?? TrailPath.Stationary;
        TrailAxis.ItemsSource = Enum.GetValues<TrailForwardAxis>();
        TrailAxis.SelectedItem = preferences?.TrailAxis ?? TrailForwardAxis.Auto;
        TrailSpeed.Value = preferences?.TrailSpeed ?? 180;
        TrailRadius.Value = preferences?.TrailRadius ?? 200;
        void SyncTrailExport() => _export.SetTrailPreview((TrailPath)TrailMotion.SelectedItem, (int)TrailRadius.Value,
            (int)TrailSpeed.Value, (TrailForwardAxis)TrailAxis.SelectedItem);
        SyncTrailExport();
        TrailMotion.SelectionChanged += TrailSettingChanged;
        TrailAxis.SelectionChanged += TrailSettingChanged;
        void TrailSettingChanged(object sender, SelectionChangedEventArgs args)
        {
            ApplyTrailMotion();
            SyncTrailExport();
            if (_playing != null) RestartPlayback();
        }
        foreach (var slider in new[] { TrailSpeed, TrailRadius })
        {
            slider.ValueChanged += (_, _) =>
            {
                ApplyTrailMotion();
                // Keep live dragging cheap even for effects with large animated sheets.
                if (!slider.IsMouseCaptureWithin) SyncTrailExport();
            };
            slider.LostMouseCapture += (_, _) => SyncTrailExport();
        }
        SelectionHistory.Current.Attach(Archives, "archives", item => ((ArchiveInfo)item).RelativePath,
            item => ((ArchiveInfo)item).LibraryLabel);
        Archives.ItemsSource = archives;
        Archives.SelectedItem = archives.Contains(selected) ? selected : archives.FirstOrDefault();
    }

    protected override void OnPreviewMouseDown(MouseButtonEventArgs e)
    {
        base.OnPreviewMouseDown(e);
        if (e.ChangedButton is not (MouseButton.XButton1 or MouseButton.XButton2)) return;
        e.Handled = true;
        NavigateHistory(e.ChangedButton == MouseButton.XButton1 ? -1 : 1);
    }

    private void NavigateHistory(int step)
    {
        if (IsExporting || !IsEnabled) return;
        // Consecutive clicks can arrive before the previous archive finishes loading.
        var index = (_requestedIndex ?? _historyIndex) + step;
        if (index < 0 || index >= _history.Count) return;
        PreviewSystem(_history[index], index);
    }

    private void RecordPreview(QueuedSystem item)
    {
        if (_requestedIndex is int index && _history[index] == item)
        {
            _historyIndex = index;
            _requestedIndex = null;
            return;
        }
        _requestedIndex = null;
        if (_historyIndex >= 0 && _history[_historyIndex] == item) return;
        _history.RemoveRange(_historyIndex + 1, _history.Count - _historyIndex - 1);
        _history.Add(item);
        if (_history.Count > 100) _history.RemoveAt(0);
        _historyIndex = _history.Count - 1;
    }

    private void PreviewSystem(QueuedSystem item, int? historyIndex = null)
    {
        if (IsExporting) return;
        _requestedIndex = historyIndex;
        _restore = null;
        _pendingPreview = null;
        var archive = Archives.Items.Cast<ArchiveInfo>().FirstOrDefault(a =>
            a.RelativePath.Equals(item.Archive, StringComparison.OrdinalIgnoreCase));
        if (archive == null)
        {
            _requestedIndex = null;
            Status.Text = $"Cannot preview {item.Name}. Source unavailable: {item.Archive}";
            return;
        }
        _pendingPreview = item;
        if (!ReferenceEquals(Archives.SelectedItem, archive)) Archives.SelectedItem = archive;
        else if (_catalog != null) SelectPreview(item);
        else if (_scan == null) LoadArchive();
    }

    private void SelectPreview(QueuedSystem item)
    {
        var entry = _catalog?.Entries.FirstOrDefault(e => e.Id == item.Id &&
            e.Name.Equals(item.Name, StringComparison.OrdinalIgnoreCase));
        if (entry == null)
        {
            _requestedIndex = null;
            _pendingPreview = null;
            Status.Text = $"Cannot preview {item.Name}. System missing from {item.Archive}.";
            return;
        }
        if (!Systems.Items.Contains(entry)) Filter(entry);
        var selected = ReferenceEquals(Systems.SelectedItem, entry);
        if (selected && Hierarchy.Items.Count > 0)
        {
            var root = (TreeViewItem)Hierarchy.Items[0];
            if (root.IsSelected) RestartPlayback();
            else root.IsSelected = true;
            RecordPreview(item);
        }
        else if (!selected || _load == null)
        {
            if (selected) Systems.SelectedItem = null;
            Systems.SelectedItem = entry;
        }
        _pendingPreview = null;
        Systems.ScrollIntoView(entry);
    }

    private void ArchiveChanged(object sender, SelectionChangedEventArgs args) => LoadArchive();

    private async void LoadArchive()
    {
        ClearSound(archiveChanged: true);
        _scan?.Cancel();
        _load?.Cancel();
        _catalog = null;
        RecentRow.Visibility = Visibility.Collapsed;
        Systems.ItemsSource = null;
        ClearPreview();
        if (Archives.SelectedItem is not ArchiveInfo archive) return;
        if (_pendingPreview == null || !_pendingPreview.Archive.Equals(archive.RelativePath, StringComparison.OrdinalIgnoreCase))
        {
            _pendingPreview = null;
            _requestedIndex = null;
        }
        if (_restore?.Archive != archive.RelativePath) _restore = null;
        using var scan = new CancellationTokenSource();
        _scan = scan;
        Count.Text = "Scanning…";
        Status.Text = $"Finding particle systems in {archive.LibraryLabel}…";
        Activity.Visibility = Visibility.Visible;
        try
        {
            var catalog = new AssetPreviewService.ParticleCatalog(archive.FullPath, _resolver);
            await Task.Run(() => catalog.Scan(scan.Token), scan.Token);
            if (scan.IsCancellationRequested) return;
            _catalog = catalog;
            var item = _restore?.SystemId is uint id ? catalog.Entries.FirstOrDefault(e => e.Id == id) : null;
            Filter(item);
            if (_pendingPreview != null) SelectPreview(_pendingPreview);
            else if (item != null)
            {
                Systems.SelectedItem = item;
                Systems.ScrollIntoView(item);
            }
            else _restore = null;
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            if (!scan.IsCancellationRequested)
            {
                _pendingPreview = null;
                _requestedIndex = null;
                Count.Text = "Scan failed";
                Status.Text = e.Message;
            }
        }
        finally { if (_scan == scan) { _scan = null; UpdateActivity(); } }
    }

    private void SearchChanged(object sender, RoutedEventArgs args) => Filter();

    private void Filter(ParticleEntry? reveal = null)
    {
        if (_catalog == null) return;
        var terms = Search.Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var results = _catalog.Entries.Where(e => (Parents.IsChecked != true || e.ChildCount > 0) &&
            terms.All(t => e.Name.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                           e.Source.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                           $"0x{e.Id:x8}".Contains(t, StringComparison.OrdinalIgnoreCase)))
            .OrderBy(e => e.Name, StringComparer.OrdinalIgnoreCase).ToArray();
        Count.Text = $"{results.Length:N0} / {_catalog.Entries.Count:N0} systems";
        // Keep the user's filters intact when the queue points outside the results.
        if (reveal != null && !results.Contains(reveal))
        {
            results = [reveal, .. results];
            Count.Text += " + selected";
        }
        Systems.ItemsSource = results;
        RefreshRecent();
        Status.Text = results.Length == 0
            ? "No matching systems. Change the search or choose another source."
            : "Select a system to play it. Select an emitter or child in the tree to preview it alone.";
        if (_catalog.Skipped > 0) Status.Text += $" Skipped {_catalog.Skipped} unreadable entries.";
    }

    private string SystemGroup => "systems/" + ((ArchiveInfo)Archives.SelectedItem).RelativePath;

    private void RefreshRecent()
    {
        var recent = SelectionHistory.Current.Matches(SystemGroup, Systems.Items.Cast<ParticleEntry>(),
            item => item.Id.ToString("x8")).ToArray();
        RecentSystems.ItemsSource = recent;
        RecentRow.Visibility = recent.Length == 0 ? Visibility.Collapsed : Visibility.Visible;
        RecentSystems.SelectedItem = Systems.SelectedItem;
    }

    private void ChooseRecent(object sender, SelectionChangedEventArgs args)
    {
        if (RecentSystems.SelectedItem is not ParticleEntry item || ReferenceEquals(item, Systems.SelectedItem)) return;
        Systems.SelectedItem = item;
        Systems.ScrollIntoView(item);
    }

    private void ClearPreview()
    {
        ClearSound();
        Hierarchy.Items.Clear();
        _playing = null;
        TrailControls.IsEnabled = false;
        _export.SelectSystem(null);
        Source2Button.IsEnabled = false;
        Viewport.ClearParticles();
        TitleText.Text = "Select a particle system";
        TitleText.ToolTip = null;
    }

    private async void SystemChanged(object sender, SelectionChangedEventArgs args)
    {
        _load?.Cancel();
        ClearPreview();
        if (Systems.SelectedItem is not ParticleEntry item || _catalog is not {} catalog) return;
        var fromPreview = _pendingPreview?.Id == item.Id;
        if (!fromPreview) _requestedIndex = null;
        using var load = new CancellationTokenSource();
        _load = load;
        Status.Text = $"Loading emitters and textures for {item.Name}…";
        Activity.Visibility = Visibility.Visible;
        TitleText.Text = item.Name;
        TitleText.ToolTip = $"{item.Source}   ·   0x{item.Id:x8}";
        try
        {
            var system = await Task.Run(() => catalog.Load(item, load.Token), load.Token);
            if (load.IsCancellationRequested) return;
            if (!fromPreview && _restore?.SystemId != item.Id)
                SelectionHistory.Current.Remember(SystemGroup, item.Id.ToString("x8"));
            RefreshRecent();
            var root = SystemNode(system, []);
            Hierarchy.Items.Add(root);
            root.IsExpanded = true;
            var target = root;
            if (_restore?.SystemId == item.Id && _restore.LayerPath is {} path)
            {
                foreach (var key in path)
                {
                    var next = target.Items.Cast<TreeViewItem>().Where((child, i) => $"{i}:{child.Header}" == key).FirstOrDefault();
                    if (next is not { IsEnabled: true }) { target = root; break; }
                    target.IsExpanded = true;
                    target = next;
                }
            }
            _restore = null;
            target.IsSelected = true;
            RecordPreview(new(((ArchiveInfo)Archives.SelectedItem).RelativePath, item.Id, item.Name));
            if (target != root) target.BringIntoView();
        }
        catch (OperationCanceledException) { }
        catch (Exception e)
        {
            if (!load.IsCancellationRequested) { _requestedIndex = null; Status.Text = e.Message; }
        }
        finally { if (_load == load) { _load = null; UpdateActivity(); } }
    }

    private void UpdateActivity() => Activity.Visibility =
        _scan != null || _load != null ? Visibility.Visible : Visibility.Collapsed;

    private static TreeViewItem SystemNode(ParticleSystemDefinition system, HashSet<uint> visited)
    {
        var node = new TreeViewItem { Header = system.DisplayName, Tag = system,
            ContextMenu = Controls.ParticleNameMenu.Create(system.Name) };
        if (!visited.Add(system.PathHash)) return node;
        var trailAxis = system.InferTrailAxis();
        foreach (var emitter in system.Emitters.OrderByDescending(e => e.Children.Length))
        {
            var branch = new TreeViewItem
            {
                Header = emitter.DisplayName, ToolTip = emitter.Details, IsExpanded = emitter.Children.Length > 0,
                Tag = new ParticleSystemDefinition(emitter.Name, system.PathHash, [emitter])
                    { SoundEvents = system.SoundEvents, ParentTrailAxis = trailAxis }
            };
            foreach (var child in emitter.Children)
            {
                var nested = child.System is {} resolved ? SystemNode(resolved, visited) :
                    new TreeViewItem { Header = $"Unresolved {child.Name} 0x{(child.Effect != 0 ? child.Effect : child.Key):x8}", IsEnabled = false };
                nested.Header = (emitter.EmitOnDeath ? "On death · " : "On birth · ") + nested.Header;
                branch.Items.Add(nested);
            }
            node.Items.Add(branch);
        }
        return node;
    }

    private void NodeChanged(object sender, RoutedPropertyChangedEventArgs<object> args)
    {
        if (args.NewValue is not TreeViewItem { Tag: ParticleSystemDefinition system }) return;
        if (_playing?.PathHash != system.PathHash) ClearSound();
        _playing = system;
        Source2Button.IsEnabled = !IsExporting;
        TitleText.Text = system.DisplayName;
        var emitters = system.AllEmitters().ToArray();
        var missing = emitters.SelectMany(e => e.Children).Count(c => c.System == null);
        Status.Text = $"{emitters.Length} emitters including children   ·   {emitters.Count(e=>e.Texture!=null)} textured   ·   Drag to orbit, scroll to zoom.";
        if (missing > 0) Status.Text += $" {missing} unresolved child links.";
        PrepareExport();
        UpdatePreview();
        Restart(sender, args);
    }

    private void PrepareExport()
    {
        if (_playing == null || ExportToggle.IsChecked != true) return;
        // Layer nodes share their owning system's path hash. The queue always
        // reloads a complete catalog entry, even during a single-layer preview.
        var entry = _catalog?.Entries.FirstOrDefault(e => e.Id == _playing.PathHash);
        _export.SelectSystem(_playing, entry != null && Archives.SelectedItem is ArchiveInfo archive
            ? new(archive.RelativePath, entry.Id, entry.Name) : null);
    }

    private bool ShowApproximation => ExportToggle.IsChecked == true && _export?.Approximate == true;

    private void UpdatePreview()
    {
        if (_playing == null) return;
        var approximate = ShowApproximation;
        IncludeChildren.IsEnabled = !approximate;
        var system = approximate ? _export!.Simulation : _playing;
        ConfigureEmitters(system, approximate ? _export!.WithChildren : IncludeChildren.IsChecked == true);
        Viewport.SetParticleSystem(system, resetView: false);
        Viewport.SetParticlesPaused(_paused || _soundLoad != null);
        ApplySpeed();
    }

    private void ToggleExport(object sender, RoutedEventArgs args)
    {
        ExportGroup.Visibility = ExportToggle.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        PrepareExport();
        UpdatePreview();
    }

    private void AnalyzeSource2(object sender, RoutedEventArgs args)
    {
        if (_playing == null) return;
        if (ExportToggle.IsChecked != true)
        {
            ExportToggle.IsChecked = true;
            ToggleExport(sender, args);
        }
        _export!.ShowAnalysis();
    }

    private void Restart(object sender, RoutedEventArgs args) => RestartPlayback();

    private void RestartPlayback()
    {
        _paused = false;
        PauseButton.Content = "Pause";
        Viewport.SetParticlesPaused(false);
        Viewport.RestartParticles();
        PlayLinkedSound();
    }

    private void Pause(object sender, RoutedEventArgs args)
    {
        _paused = !_paused;
        PauseButton.Content = _paused ? "Resume" : "Pause";
        Viewport.SetParticlesPaused(_paused || _soundLoad != null);
        try { _soundPlayer.SetPaused(_paused); }
        catch (System.Runtime.InteropServices.COMException ex) { SoundStatus.Text = ex.Message; }
    }

    private void ConfigureEmitters(ParticleSystemDefinition? system, bool children)
    {
        Viewport.SetParticleChildren(children);
        TrailControls.IsEnabled = system != null && (children ? system.AllEmitters() : system.Emitters)
            .Any(e => !e.Disabled && e.ViewerEnabled && e.Primitive == ParticlePrimitive.Trail);
        ApplyTrailMotion();
    }

    private void ApplyTrailMotion()
    {
        var path = TrailControls.IsEnabled && TrailMotion.SelectedItem is TrailPath selected
            ? selected : TrailPath.Stationary;
        TrailSpeed.IsEnabled = path != TrailPath.Stationary;
        TrailAxis.IsEnabled = path != TrailPath.Stationary;
        Viewport.SetTrailMotion(path, (float)TrailSpeed.Value, (TrailForwardAxis)TrailAxis.SelectedItem, (float)TrailRadius.Value);
    }

    private void ChildrenChanged(object sender, RoutedEventArgs args)
    {
        ConfigureEmitters(_playing, IncludeChildren.IsChecked == true);
        if (_playing != null) Restart(sender,args);
    }

    private void SpeedChanged(object sender, SelectionChangedEventArgs args) => ApplySpeed();

    private void ApplySpeed()
    {
        var speed = Speed.SelectedIndex switch { 0 => .25f, 1 => .5f, 3 => 2f, _ => 1f };
        Viewport.SetParticlePlaybackSpeed(ShowApproximation ? speed / _export!.Duration : speed);
    }

    private void LoopChanged(object sender, RoutedEventArgs args) =>
        Viewport.SetParticleReplay(Loop.IsChecked == true ? 5 : 0);

    private void ResetCamera(object sender, RoutedEventArgs args) => Viewport.ResetView();

    internal void Shutdown()
    {
        ClearSound(archiveChanged: true);
        _soundPlayer.Dispose();
        _scan?.Cancel();
        _load?.Cancel();
        Viewport.Dispose();
    }
}
