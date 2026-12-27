using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using LeagueVfxViewer.Models;
using LeagueVfxViewer.Services;
using LeagueVfxViewer.Source2;
using Microsoft.Win32;

namespace LeagueVfxViewer;

public partial class ParticleExportPanel : UserControl
{
    private ParticleSystemDefinition? _root;
    private ParticleExport? _package;
    private TrailPreviewMotion? _trailMotion;
    private ResourceCompiler? _compiler;
    private readonly ParticleExportQueue? _queue;
    private QueuedSystem? _candidate;
    private bool _stopRequested;
    private string? _queueResult;
    private string? _settingsError;
    private string _individualStatus = "";

    private string? _restoreFile;

    internal void CapturePreferences(ViewerPreferences prefs)
    {
        prefs.Approximate = Approximate;
        prefs.ExportChildren = WithChildren;
        prefs.ExportTrailMotion = ExportTrailMotion.IsChecked == true;
        prefs.TrailBlend = (TrailBlendMode)TrailBlend.SelectedIndex;
        prefs.RibbonOrientation = (TrailOrientation)RibbonOrientation.SelectedIndex;
        prefs.NarrowTrailTurns = NarrowTrailTurns.IsChecked == true;
        prefs.Textures = Textures.IsChecked == true;
        prefs.Models = Models.IsChecked == true;
        prefs.Blend = TranslucentModels.IsChecked == true;
        prefs.QueueTab = QueueTab.IsSelected;
        prefs.QueueSelection = (QueueList.SelectedItem as QueuedSystem)?.Name;
        prefs.Addon = Destination.SelectedItem as string;
        prefs.ExportFile = FilePicker.SelectedItem as string ?? _restoreFile;
        const System.Globalization.NumberStyles style = System.Globalization.NumberStyles.Float;
        var culture = System.Globalization.CultureInfo.CurrentCulture;
        if (float.TryParse(Scale.Text, style, culture, out var scale) && scale is > 0 and <= 100) prefs.Scale = scale;
        if (float.TryParse(DurationScale.Text, style, culture, out var duration) && duration is >= .25f and <= 4) prefs.Duration = duration;
    }

    public ParticleExportPanel(ParticleSystemDefinition? root, bool children, ParticleExportQueue? queue = null,
        ViewerPreferences? preferences = null)
    {
        InitializeComponent();
        Controls.ParticleNameMenu.Attach(QueueList);
        _queue = queue;
        _root = root;
        Heading.Text = root?.Name ?? "Select a particle system";
        if (queue == null) QueueTab.Visibility = Visibility.Collapsed;
        else
        {
            QueueList.ItemsSource = queue.Items;
            QueueList.SelectedItem = queue.Items.FirstOrDefault(item => item.Name == preferences?.QueueSelection);
            ExportTabs.SelectedIndex = (preferences?.QueueTab ?? (root == null && queue.Items.Count > 0)) ? 1 : 0;
            ExportTabs.SelectionChanged += (_, args) =>
            {
                if (args.OriginalSource != ExportTabs) return;
                if (QueueTab.IsSelected) _individualStatus = Status.Text;
                Status.Text = QueueTab.IsSelected ? QueueStatus : _individualStatus;
            };
        }
        Children.IsChecked = preferences?.ExportChildren ?? children;
        if (preferences != null)
        {
            Mode.SelectedIndex = preferences.Approximate ? 1 : 0;
            Textures.IsChecked = preferences.Textures;
            Models.IsChecked = preferences.Models;
            ExportTrailMotion.IsChecked = preferences.ExportTrailMotion;
            TrailBlend.SelectedIndex = (int)preferences.TrailBlend;
            RibbonOrientation.SelectedIndex = (int)preferences.RibbonOrientation;
            NarrowTrailTurns.IsChecked = preferences.NarrowTrailTurns;
            TranslucentModels.IsChecked = preferences.Blend;
            Scale.Text = preferences.Scale.ToString(System.Globalization.CultureInfo.CurrentCulture);
            DurationScale.Text = preferences.Duration.ToString(System.Globalization.CultureInfo.CurrentCulture);
            _restoreFile = preferences.ExportFile;
        }
        Mode.SelectionChanged += (_, _) => PreviewChanged?.Invoke();
        Scale.TextChanged += (_, _) => RefreshPackage();
        DurationScale.TextChanged += (_, _) => RefreshPackage();
        Textures.Checked += (_, _) => RefreshPackage();
        Textures.Unchecked += (_, _) => RefreshPackage();
        Models.Click += (_, _) => RefreshPackage();
        ExportTrailMotion.Click += (_, _) => RefreshPackage(notifyPreview: false);
        TrailBlend.SelectionChanged += (_, _) => RefreshPackage(notifyPreview: false);
        RibbonOrientation.SelectionChanged += (_, _) => RefreshPackage();
        NarrowTrailTurns.Click += (_, _) => RefreshPackage();
        TranslucentModels.Click += (_, _) => RefreshPackage();
        SelectionHistory.Current.Attach(FilePicker, () => "export/" + _root?.Name);
        Destination.ItemsSource = SelectionHistory.Current.Get("addons").Where(Directory.Exists).ToArray();
        if (preferences?.Addon is {} addon && Directory.Exists(addon) && !Destination.Items.Contains(addon))
            Destination.ItemsSource = Destination.Items.Cast<string>().Prepend(addon).Take(5).ToArray();
        if (Destination.Items.Count > 0)
            Destination.SelectedIndex = Math.Max(0, Destination.Items.IndexOf(preferences?.Addon));
        Destination.SelectionChanged += (_, _) =>
        {
            if (Destination.SelectedItem is string path && (Destination.IsDropDownOpen || Destination.IsKeyboardFocusWithin))
                SelectionHistory.Current.Remember("addons", path);
            RefreshPackage();
        };
        RefreshPackage();
    }

    internal event Action? PreviewChanged;
    internal event Action<QueuedSystem>? QueuePreviewRequested;
    internal event Action<bool>? BusyChanged;
    internal bool Approximate => Mode.SelectedIndex == 1;
    internal ParticleSystemDefinition? Simulation => _package?.Preview;
    internal float Duration => _package?.DurationScale ?? 1;
    internal bool WithChildren => Children.IsChecked == true;

    internal void SetTrailPreview(TrailPath path, int radius, int speed, TrailForwardAxis axis)
    {
        TrailPreviewMotion? motion = path == TrailPath.Stationary ? null : new(path == TrailPath.Square, radius, speed)
        {
            YForward = axis == TrailForwardAxis.Auto ? null : axis == TrailForwardAxis.Y
        };
        if (_trailMotion == motion) return;
        _trailMotion = motion;
        ExportTrailMotion.IsEnabled = motion != null;
        ExportTrailMotion.Content = motion == null ? "Include trail preview motion" :
            $"Include {path.ToString().ToLowerInvariant()} motion ({radius} units, {speed}°/s)";
        if (ExportTrailMotion.IsChecked == true && _root != null) RefreshPackage(notifyPreview: false);
    }

    internal void SelectSystem(ParticleSystemDefinition? root, QueuedSystem? candidate = null)
    {
        if (ReferenceEquals(root, _root) && candidate == _candidate) return;
        _root = root;
        _candidate = candidate;
        Heading.Text = root?.Name ?? "Select a particle system";
        FilePicker.SelectedItem = null;
        // A preview requested just before a batch can finish loading during export.
        var progress = !ExportTabs.IsEnabled ? Status.Text : null;
        RefreshPackage();
        if (progress != null) Status.Text = progress;
    }

    internal void ShowAnalysis()
    {
        if (_root == null) return;
        Individual.IsSelected = true;
        FilePicker.SelectedItem = null;
        TextureImage.Visibility = Visibility.Collapsed;
        Contents.Visibility = Visibility.Visible;
        Contents.Text = Source2Analysis.Report(_root, WithChildren, Textures.IsChecked == true, Models.IsChecked == true);
        Contents.ScrollToHome();
        Contents.Focus();
    }

    private void ChangeChildren(object sender, RoutedEventArgs args) => RefreshPackage();

    private void Browse(object sender, RoutedEventArgs args)
    {
        var picker = new OpenFolderDialog { Title = @"Select the CS2 addon root (content\csgo_addons\your_addon)" };
        if (picker.ShowDialog(Window.GetWindow(this)) != true) return;
        SelectionHistory.Current.Remember("addons", picker.FolderName);
        Destination.ItemsSource = SelectionHistory.Current.Get("addons").Where(Directory.Exists).ToArray();
        Destination.SelectedIndex = 0;
    }

    private string Addon => Destination.SelectedItem as string ?? "";

    private void SetBusy(bool busy, bool batch = false)
    {
        Activity.IsIndeterminate = busy;
        if (busy) Activity.Value = 0;
        Activity.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
        ProgressCount.Text = "";
        if (batch)
        {
            Options.IsEnabled = ExportTabs.IsEnabled = QueueActions.IsEnabled = DestinationRow.IsEnabled = !busy;
            ClearButton.IsEnabled = !busy && LeagueCleanup.IsContentAddon(Addon);
            StopButton.Visibility = busy ? Visibility.Visible : Visibility.Collapsed;
            StopButton.IsEnabled = busy;
        }
        else IsEnabled = !busy;
        BusyChanged?.Invoke(busy);
    }

    private async void ClearExports(object sender, RoutedEventArgs args)
    {
        if (!IsEnabled || !LeagueCleanup.IsContentAddon(Addon)) return;
        var path = Addon;
        SetBusy(true);
        try
        {
            Status.Text = "Checking League exports...";
            var plan = await Task.Run(() => new LeagueCleanup(path));
            if (plan.SourceCount + plan.CompiledCount == 0)
            {
                Status.Text = "No League exports found in this addon.";
                return;
            }
            var message = $"Permanently delete all League exports in this addon?\n\n" +
                $"{plan.SourceCount:N0} source files in {plan.ContentAddon}\n" +
                $"{plan.CompiledCount:N0} compiled files in {plan.GameAddon}\n\n" +
                "This includes manually edited assets in particles\\league, materials\\particle\\league and models\\league. This cannot be undone.";
            if (MessageBox.Show(Window.GetWindow(this), message, "Clear League exports", MessageBoxButton.YesNo,
                    MessageBoxImage.Warning, MessageBoxResult.No) != MessageBoxResult.Yes)
            {
                Status.Text = "Cleanup cancelled.";
                return;
            }
            Status.Text = "Removing League exports...";
            var removed = await Task.Run(plan.Delete);
            RefreshPackage();
            Status.Text = $"Removed {removed:N0} League files.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Status.Text = ex.Message;
        }
        finally { SetBusy(false); }
    }

    private sealed record Settings(bool Children, float Scale, string Addon, bool Textures, float Duration, bool Models, bool Blend,
        TrailPreviewMotion? Motion, TrailBlendMode TrailBlend, TrailOrientation Orientation, bool NarrowTurns)
    {
        public ParticleExport Build(ParticleSystemDefinition system) =>
            ParticleExport.Build(system, Children, Scale, Addon, Textures, Duration, Models, Blend, Motion, TrailBlend, Orientation, NarrowTurns);
    }

    private Settings ReadSettings()
    {
        if (!float.TryParse(Scale.Text, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.CurrentCulture, out var scale))
            throw new ArgumentException("Enter a numeric world scale.");
        if (!float.TryParse(DurationScale.Text, System.Globalization.NumberStyles.Float,
                System.Globalization.CultureInfo.CurrentCulture, out var duration))
            throw new ArgumentException("Enter a numeric duration multiplier.");
        ParticleExport.ValidateOptions(scale, duration, Addon);
        return new(WithChildren, scale, Addon, Textures.IsChecked == true, duration,
            Models.IsChecked == true, TranslucentModels.IsChecked == true, ExportTrailMotion.IsChecked == true ? _trailMotion : null,
            (TrailBlendMode)TrailBlend.SelectedIndex, (TrailOrientation)RibbonOrientation.SelectedIndex, NarrowTrailTurns.IsChecked == true);
    }

    private void RefreshPackage(bool notifyPreview = true)
    {
        var selected = FilePicker.SelectedItem as string ?? _restoreFile;
        ClearButton.IsEnabled = LeagueCleanup.IsContentAddon(Addon);
        SaveButton.IsEnabled = false;
        CompileButton.IsEnabled = false;
        _compiler = null;
        _package = null;
        _queueResult = null;
        _settingsError = null;
        Summary.Text = Contents.Text = "";
        TextureImage.Source = null;
        TextureImage.Visibility = Visibility.Collapsed;
        Contents.Visibility = Visibility.Visible;
        FilePicker.ItemsSource = null;
        Settings? settings = null;
        try
        {
            settings = ReadSettings();
            _compiler = ResourceCompiler.Find(Addon);
            if (_root == null)
            {
                _individualStatus = "Select a system or layer to export it individually.";
                Status.Text = QueueTab.IsSelected ? QueueStatus : _individualStatus;
                return;
            }
            _package = settings.Build(_root);
            _restoreFile = null;
            FilePicker.ItemsSource = _package.Files.Keys.Concat(_package.Images.Keys).Concat(_package.SheetFrames).ToArray();
            FilePicker.SelectedItem = selected != null && FilePicker.Items.Contains(selected) ? selected : "report.txt";
            Summary.Text = $"{_package.Layers} layers · {_package.TextureCount} textures · {_package.SheetCount} sheets";
            if (Models.IsChecked == true) Summary.Text += $" · {_package.Files.Keys.Count(k => k.EndsWith(".vmdl"))} models";
            var existing = File.Exists(Path.Combine(Addon, _package.ParticleFolder, "main.vpcf"));
            SaveButton.IsEnabled = _package.Layers > 0 && Directory.Exists(Addon);
            CompileButton.IsEnabled = _compiler != null && SaveButton.IsEnabled;
            CompileButton.ToolTip = _compiler?.Executable ?? "Select an installed CS2 content addon with Workshop Tools.";
            Status.Text = _package.Layers == 0 ? "No supported layers. See report.txt for details." :
                Addon.Length == 0 ? @"Choose the addon root under content\csgo_addons. Resource folders are created automatically." :
                existing ? "Export will replace matching files and keep all other files." :
                $"{_package.ParticleFolder}/main.vpcf" + (_package.TextureCount > 0 ? $"\n{_package.TextureFolder}/" : "");
            _individualStatus = Status.Text;
            if (QueueTab.IsSelected) Status.Text = QueueStatus;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            if (settings == null) _settingsError = ex.Message;
            _individualStatus = ex.Message;
            Status.Text = QueueTab.IsSelected ? QueueStatus : _individualStatus;
        }
        finally { UpdateQueue(); }
        if (notifyPreview && Approximate) PreviewChanged?.Invoke();
    }

    private void SelectFile(object sender, SelectionChangedEventArgs args)
    {
        if (FilePicker.SelectedItem is string file && _package != null)
        {
            var image = _package.PreviewImage(file);
            var isImage = image != null;
            TextureImage.Visibility = isImage ? Visibility.Visible : Visibility.Collapsed;
            Contents.Visibility = isImage ? Visibility.Collapsed : Visibility.Visible;
            TextureImage.Source = image == null ? null : ExportTexture.Bitmap(image);
            if (isImage) return;
            Contents.Text = _package.Files[file];
            Contents.ScrollToHome();
        }
    }

    private string QueueStatus => _queue?.LoadError ?? _settingsError ?? _queueResult ??
        (_queue?.Items.Count == 0 ? "Select a particle system and add it to the queue." :
        !Directory.Exists(Addon) ? "Choose a destination for the queue." :
        "Each system gets its own folder. Matching exports will be replaced.");

    private void UpdateQueue()
    {
        if (_queue == null) return;
        ExportAllButton.IsEnabled = _settingsError == null && _queue.Items.Count > 0 && Directory.Exists(Addon);
        CompileAllButton.IsEnabled = ExportAllButton.IsEnabled && _compiler != null;
        CompileAllButton.ToolTip = _compiler?.Executable ?? "Select an installed CS2 content addon with Workshop Tools.";
        QueueTab.Header = $"Saved _queue ({_queue.Items.Count})";
        var added = _candidate != null && _queue.Items.Contains(_candidate);
        AddButton.Content = added ? "Already queued" : "_Add system";
        AddButton.IsEnabled = _candidate != null && !added && _queue.LoadError == null;
        AddButton.ToolTip = _candidate == null ? "Select a system in the browser." : $"Add the full system {_candidate.Name}";
        RemoveButton.IsEnabled = QueueList.SelectedItem != null;
        QueueHint.Text = _candidate == null ? "All systems use the settings above. The list stays saved after export." :
            $"Full system: {_candidate.Name}";
    }

    private bool _editingQueue;

    private void QueueSelectionChanged(object sender, SelectionChangedEventArgs args)
    {
        RemoveButton.IsEnabled = QueueList.SelectedItem != null;
        // List edits and batch progress also move the highlight.
        if (!_editingQueue && ExportTabs.IsEnabled && QueueList.SelectedItem is QueuedSystem item)
            QueuePreviewRequested?.Invoke(item);
    }

    private void ReplayQueueItem(object sender, MouseButtonEventArgs args)
    {
        // Clicking a highlighted row doesn't raise SelectionChanged.
        if (args.ChangedButton == MouseButton.Left && args.OriginalSource is DependencyObject source &&
            ItemsControl.ContainerFromElement(QueueList, source) is ListBoxItem { IsSelected: true, Content: QueuedSystem item })
            QueuePreviewRequested?.Invoke(item);
    }

    private void QueueKeyDown(object sender, KeyEventArgs args)
    {
        if (args.Key != Key.Enter || QueueList.SelectedItem is not QueuedSystem item) return;
        QueuePreviewRequested?.Invoke(item);
        args.Handled = true;
    }

    private void AddQueued(object sender, RoutedEventArgs args)
    {
        if (_candidate != null) ChangeQueue(_candidate, true);
    }

    private void RemoveQueued(object sender, RoutedEventArgs args)
    {
        if (QueueList.SelectedItem is QueuedSystem item) ChangeQueue(item, false);
    }

    private void ChangeQueue(QueuedSystem item, bool add)
    {
        if (_queue == null) return;
        try
        {
            var index = QueueList.SelectedIndex;
            if (add) _queue.Add(item);
            else _queue.Remove(item);
            _queueResult = null;
            _editingQueue = true;
            QueueList.ItemsSource = _queue.Items;
            QueueList.SelectedIndex = add ? _queue.Items.Count - 1 : Math.Min(index, _queue.Items.Count - 1);
            if (QueueList.SelectedItem != null) QueueList.ScrollIntoView(QueueList.SelectedItem);
            UpdateQueue();
            Status.Text = QueueStatus;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            Status.Text = $"Queue unchanged. {ex.Message}";
        }
        finally { _editingQueue = false; }
    }

    private void StopQueue(object sender, RoutedEventArgs args)
    {
        _stopRequested = true;
        StopButton.IsEnabled = false;
    }

    private async void ExportQueue(object sender, RoutedEventArgs args)
    {
        if (_queue == null || _queue.Items.Count == 0 || !QueueActions.IsEnabled) return;
        var items = _queue.Items;
        var compiler = sender == CompileAllButton ? _compiler : null;
        var load = _queue.CreateLoader();
        var failures = new List<string>();
        _stopRequested = false;
        SetBusy(true, batch: true);
        try
        {
            var settings = ReadSettings();
            var done = 0;
            foreach (var item in items)
            {
                if (_stopRequested) break;
                var prefix = $"{done + 1}/{items.Count}  {item.Name}";
                QueueList.SelectedItem = item;
                QueueList.ScrollIntoView(item);
                Activity.IsIndeterminate = true;
                ProgressCount.Text = "";
                Status.Text = $"{prefix}\nLoading system…";
                try
                {
                    var package = await Task.Run(() => settings.Build(load(item)));
                    if (package.Layers == 0) throw new InvalidDataException("No supported layers.");
                    await SavePackage(package, compiler, prefix + "\n");
                }
                catch (Exception ex) when (ex is not OutOfMemoryException)
                {
                    failures.Add($"{item.Name} — {ex.Message}");
                }
                done++;
            }
            var summary = $"{done - failures.Count} of {items.Count} {(compiler == null ? "exported" : "exported and compiled")}.";
            if (done < items.Count) summary += $" Stopped with {items.Count - done} remaining.";
            if (failures.Count > 0) summary += $" {failures.Count} failed.\n" + string.Join("\n", failures);
            Status.Text = _queueResult = summary;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException)
        {
            Status.Text = ex.Message;
        }
        finally { SetBusy(false, batch: true); }
    }

    private async void Export(object sender, RoutedEventArgs args)
    {
        if (_package is not { } package || !IsEnabled) return;
        var compiler = sender == CompileButton ? _compiler : null;
        SetBusy(true);
        try
        {
            Status.Text = $"Preparing {package.Layers} layers…";
            Status.Text = await SavePackage(package, compiler, "");
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            Status.Text = ex.Message;
        }
        finally { SetBusy(false); }
    }

    private async Task<string> SavePackage(ParticleExport package, ResourceCompiler? compiler, string prefix)
    {
        bool saved = false, finished = false;
        try
        {
            var sourceProgress = new Progress<(string Phase, int Done, int Total, int Percent)>(step =>
            {
                if (saved || finished) return;
                Status.Text = prefix + step.Phase + "…";
                Activity.IsIndeterminate = false;
                Activity.Value = step.Percent;
                ProgressCount.Text = $"{step.Done:N0} / {step.Total:N0} files";
            });
            var path = await Task.Run(() => package.Save(sourceProgress));
            saved = true;
            if (compiler == null) return $"Sources exported to {path}. Compile before opening main.vpcf.";
            Activity.IsIndeterminate = true;
            ProgressCount.Text = "";
            Status.Text = prefix + "Sources saved. Starting the Source 2 compiler…";
            var progress = new Progress<string>(message => { if (!finished) Status.Text = prefix + message; });
            var count = await compiler.CompileAsync(Path.GetFileName(package.ParticleFolder), progress);
            return $"Export complete. Compiled {count} resources. Open {package.ParticleFolder}/main.vpcf in the Particle Editor.";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Runtime.InteropServices.COMException or System.ComponentModel.Win32Exception)
        {
            throw new IOException((saved ? "Sources saved. Compilation failed. " : "Export failed. ") + ex.Message, ex);
        }
        finally { finished = true; }
    }
}
