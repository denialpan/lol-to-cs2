using System.IO;
using System.Windows;
using System.Windows.Controls;
using LeagueVfxViewer.Models;
using LeagueVfxViewer.Services;

namespace LeagueVfxViewer;

public partial class ModelViewer : UserControl
{
    private readonly IReadOnlyList<ArchiveInfo> _archives;
    private readonly LeagueContentService _contentService;
    private readonly AssetPreviewService _previewService;
    private CancellationTokenSource? _cancellation;
    private ArchiveInfo? _archive;
    private bool _updatingTimeline;
    private float _fps;
    private ViewerAnimationOption[] _animations = [];
    private HashSet<ulong>? _particleAnimations;
    private CancellationTokenSource? _filterLoad;

    internal string? SelectedChampion => ChampionCombo.SelectedItem as string;
    private ViewerPreferences? _restore;

    internal void CapturePreferences(ViewerPreferences prefs)
    {
        prefs.ModelSpeed = SpeedCombo.SelectedIndex;
        prefs.WithParticlesOnly = ParticlesOnly.IsChecked == true;
        prefs.Champion = SelectedChampion;
        // A rescan or close can interrupt restoration before the combo boxes fill.
        if (_restore != null && (AnimationCombo.SelectedItem is not ViewerAnimationOption current ||
            current.Chunk.PathHash == _restore.Animation)) return;
        prefs.Animation = (AnimationCombo.SelectedItem as ViewerAnimationOption)?.Chunk.PathHash;
        prefs.ModelEffect = (ParticleCombo.SelectedItem as ParticleSystemDefinition)?.PathHash;
        prefs.Bone = BoneCombo.SelectedItem as string;
    }

    public ModelViewer(
        IReadOnlyList<ArchiveInfo> archives,
        LeagueContentService contentService,
        AssetPreviewService previewService, string? selectedChampion = null, ViewerPreferences? preferences = null)
    {
        _archives = archives;
        _contentService = contentService;
        _previewService = previewService;
        InitializeComponent();
        Controls.ParticleNameMenu.Attach(ParticleCombo);
        var history = SelectionHistory.Current;
        history.Attach(ChampionCombo, "champions");
        history.Attach(AnimationCombo, "animations", item => ((ViewerAnimationOption)item).Chunk.PathHash.ToString("x16"),
            item => ((ViewerAnimationOption)item).DisplayName);
        history.Attach(ParticleCombo, "model-particles", item => ((ParticleSystemDefinition)item).PathHash.ToString("x8"),
            item => ((ParticleSystemDefinition)item).DisplayName);
        history.Attach(BoneCombo, "bones");
        Viewport.FrameChanged += ShowFrame;
        SpeedCombo.ItemsSource = new[] { "0.25x", "0.5x", "1x", "2x" };
        _restore = preferences;
        ParticlesOnly.IsChecked = preferences?.WithParticlesOnly == true;
        SpeedCombo.SelectedIndex = preferences?.ModelSpeed ?? 2;
        var champions = archives.Select(item => item.ChampionName)
            .Where(item => !string.IsNullOrWhiteSpace(item))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(item => item, StringComparer.OrdinalIgnoreCase)
            .ToArray();
        ChampionCombo.ItemsSource = champions;
        ChampionCombo.SelectedItem = champions.FirstOrDefault(c => c == preferences?.Champion)
            ?? champions.FirstOrDefault(c => c == selectedChampion) ?? champions.FirstOrDefault();
    }

    private async void ChampionCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        _filterLoad?.Cancel();
        ParticlesOnly.Content = "With particles only";
        AnimationCombo.Items.Filter = null;
        _animations = [];
        _particleAnimations = null;
        AnimationCombo.IsEnabled = true;
        ResetTimeline();
        CancelLoad();
        Viewport.ClearMesh();
        Viewport.ClearParticles();
        AnimationCombo.ItemsSource = null;
        ParticleCombo.ItemsSource = null;
        BoneCombo.ItemsSource = null;
        if (ChampionCombo.SelectedItem is not string champion) return;
        if (_restore?.Champion != champion) _restore = null;

        _archive = _archives.FirstOrDefault(item =>
                       item.Error is null && item.Name.Equals($"{champion}.wad.client", StringComparison.OrdinalIgnoreCase))
                   ?? _archives.FirstOrDefault(item => item.Error is null &&
                       string.Equals(item.ChampionName, champion, StringComparison.OrdinalIgnoreCase));
        if (_archive is null)
        {
            ShowStatus("Champion archive unavailable", "No readable content archive was found for this champion.");
            return;
        }

        _cancellation = new CancellationTokenSource();
        var token = _cancellation.Token;
        ShowStatus("Loading animations…", $"Finding animations for {champion}…");
        Activity.Visibility = Visibility.Visible;
        try
        {
            var path = _archive.FullPath;
            var chunks = await Task.Run(() => _contentService.ReadChunks(path), token);
            if (token.IsCancellationRequested) return;
            _animations = chunks
                .Where(chunk => chunk.Kind == AssetKind.Animation &&
                                IsChampionAnimationPath(chunk.ResolvedPath, champion))
                .OrderByDescending(chunk => chunk.ResolvedPath!.Contains("/skins/base/", StringComparison.OrdinalIgnoreCase))
                .ThenBy(chunk => chunk.FileName, StringComparer.OrdinalIgnoreCase)
                .Select(chunk => new ViewerAnimationOption(chunk))
                .ToArray();
            if (_animations.Length == 0) ShowStatus("No named animations", "Synchronize asset names, then rescan content.");
            else await ApplyAnimationFilterAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            if (!token.IsCancellationRequested) ShowStatus("Could not read animations", exception.Message);
        }
        finally { if (!token.IsCancellationRequested) Activity.Visibility = Visibility.Collapsed; }
    }

    private async void ParticlesOnly_Click(object sender, RoutedEventArgs e) => await ApplyAnimationFilterAsync();

    private async Task ApplyAnimationFilterAsync()
    {
        _filterLoad?.Cancel();
        ParticlesOnly.Content = "With particles only";
        AnimationCombo.IsEnabled = true;
        if (_archive == null || _animations.Length == 0) return;
        var options = _animations;
        if (ParticlesOnly.IsChecked == true && _particleAnimations == null)
        {
            using var load = new CancellationTokenSource();
            _filterLoad = load;
            var path = _archive.FullPath;
            AnimationCombo.IsEnabled = false;
            ParticlesOnly.Content = "Finding particles…";
            Activity.Visibility = Visibility.Visible;
            try
            {
                var matches = await Task.Run(() => AssetPreviewService.FindParticleAnimations(
                    path, options.Select(o => o.Chunk), load.Token), load.Token);
                if (load.IsCancellationRequested) return;
                _particleAnimations = matches;
            }
            catch (OperationCanceledException) { return; }
            catch (Exception ex)
            {
                if (load.IsCancellationRequested) return;
                ParticlesOnly.IsChecked = false;
                StatusText.Text = $"Particle filter unavailable — {ex.Message}";
            }
            finally
            {
                if (_filterLoad == load)
                {
                    _filterLoad = null;
                    Activity.Visibility = Visibility.Collapsed;
                    ParticlesOnly.Content = "With particles only";
                    AnimationCombo.IsEnabled = true;
                }
            }
        }
        var filter = ParticlesOnly.IsChecked == true ? _particleAnimations : null;
        if (AnimationCombo.ItemsSource == null) AnimationCombo.ItemsSource = options;
        AnimationCombo.Items.Filter = filter == null ? null
            : item => filter.Contains(((ViewerAnimationOption)item).Chunk.PathHash);
        var visible = AnimationCombo.Items.Cast<ViewerAnimationOption>().ToArray();
        if (visible.Length == 0)
            ShowStatus("No animations with particles", "Uncheck With particles only to see all animations.");
        else if (AnimationCombo.SelectedIndex < 0)
        {
            var index = Array.FindIndex(visible, item => item.Chunk.PathHash == _restore?.Animation);
            AnimationCombo.SelectedIndex = index >= 0 ? index : FindDefaultAnimation(visible);
        }
    }

    private async void AnimationCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        ResetTimeline();
        CancelLoad();
        Viewport.ClearMesh();
        Viewport.ClearParticles();
        ParticleCombo.ItemsSource = null;
        BoneCombo.ItemsSource = null;
        if (_archive is null || AnimationCombo.SelectedItem is not ViewerAnimationOption option) return;

        _cancellation = new CancellationTokenSource();
        var token = _cancellation.Token;
        ShowStatus("Loading animation…", $"Loading {option.DisplayName}…");
        Activity.Visibility = Visibility.Visible;
        try
        {
            var preview = await Task.Run(() => _previewService.Load(_archive.FullPath, option.Chunk, token), token);
            if (token.IsCancellationRequested) return;
            if (preview is AnimationPreviewData { AnimatedMesh: { } mesh } animation)
            {
                Viewport.SetAnimatedMesh(mesh);
                _fps = mesh.SampleFps;
                Timeline.Maximum = mesh.FrameCount - 1;
                TimelinePanel.IsEnabled = true;
                ShowFrame(0);
                var saved = _restore?.Animation == option.Chunk.PathHash ? _restore : null;
                _restore = null;
                BoneCombo.ItemsSource = mesh.JointNames;
                BoneCombo.SelectedItem = mesh.JointNames.FirstOrDefault(name => name == saved?.Bone)
                    ?? mesh.JointNames.FirstOrDefault();
                ParticleCombo.ItemsSource = mesh.ParticleSystems;
                ParticleCombo.IsEnabled = mesh.ParticleSystems.Count > 0;
                ParticleCombo.SelectedItem = mesh.ParticleSystems.FirstOrDefault(effect => effect.PathHash == saved?.ModelEffect)
                    ?? mesh.ParticleSystems.FirstOrDefault();
                ParticleCombo.ToolTip = mesh.ParticleSystems.FirstOrDefault()?.IsAction == true
                    ? "Action plays the clip’s timed effects on their recorded bones. Choose a single effect to attach it manually."
                    : "No linked effects resolved for this clip. Choose a skin effect to preview manually.";
                PauseButton.Content = "Pause";
                StatusText.Text = $"{option.DisplayName}  |  {animation.Duration:0.##}s  |  {mesh.BindPositions.Length:N0} vertices  |  {mesh.JointNames.Count} joints";
            }
            else if (preview is PreviewErrorData error)
            {
                ShowStatus("Animation preview unavailable", error.Message);
            }
            else
            {
                ShowStatus("No companion model", "A matching SKN and SKL could not be resolved in this archive.");
            }
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            if (!token.IsCancellationRequested) ShowStatus("Animation preview failed", exception.Message);
        }
        finally { if (!token.IsCancellationRequested) Activity.Visibility = Visibility.Collapsed; }
    }

    private void ParticleCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        Viewport.SetParticleSystem(ParticleCombo.SelectedItem as ParticleSystemDefinition, resetView: false);
        Viewport.SetParticleAttachment(ParticleAttachment.Caster);
    }

    private void BoneCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (BoneCombo.SelectedIndex >= 0) Viewport.SetParticleAttachmentJoint(BoneCombo.SelectedIndex);
    }

    private void SpeedCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var speed = SpeedCombo.SelectedIndex switch { 0 => 0.25f, 1 => 0.5f, 3 => 2f, _ => 1f };
        Viewport.SetAnimationPlaybackSpeed(speed);
        Viewport.SetParticlePlaybackSpeed(speed);
    }

    private void ResetTimeline()
    {
        TimelinePanel.IsEnabled = false;
        Timeline.Maximum = 0;
        FrameLabel.Text = "No animation";
    }

    private void ShowFrame(int frame)
    {
        _updatingTimeline = true;
        Timeline.Value = frame;
        _updatingTimeline = false;
        PreviousFrame.IsEnabled = frame > 0;
        NextFrame.IsEnabled = frame < Timeline.Maximum;
        FrameLabel.Text = $"Frame {frame + 1} / {Timeline.Maximum + 1}   {frame / _fps:0.000} s";
    }

    private void Timeline_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_updatingTimeline || !TimelinePanel.IsEnabled) return;
        Seek((int)Math.Round(e.NewValue));
    }

    private void Seek(int frame)
    {
        Viewport.SeekFrame(frame);
        PauseButton.Content = "Resume";
    }

    private void PreviousFrame_Click(object sender, RoutedEventArgs e) => Seek(Viewport.CurrentFrame - 1);
    private void NextFrame_Click(object sender, RoutedEventArgs e) => Seek(Viewport.CurrentFrame + 1);

    private void PauseButton_Click(object sender, RoutedEventArgs e)
    {
        var pause = !Equals(PauseButton.Content, "Resume");
        Viewport.SetAnimationPaused(pause);
        Viewport.SetParticlesPaused(pause);
        PauseButton.Content = pause ? "Resume" : "Pause";
    }

    private void RestartButton_Click(object sender, RoutedEventArgs e)
    {
        Viewport.RestartAnimation();
        Viewport.SetAnimationPaused(false);
        Viewport.SetParticlesPaused(false);
        PauseButton.Content = "Pause";
    }

    private void ResetViewButton_Click(object sender, RoutedEventArgs e) => Viewport.ResetView();

    private void OrbitLeft_Click(object sender, RoutedEventArgs e) => Viewport.Orbit(-MathF.PI / 12, 0);
    private void OrbitRight_Click(object sender, RoutedEventArgs e) => Viewport.Orbit(MathF.PI / 12, 0);

    private void ShowStatus(string title, string message)
    {
        StatusText.Text = $"{title}  ·  {message}";
    }

    private static int FindDefaultAnimation(IReadOnlyList<ViewerAnimationOption> options)
    {
        if (options.Count == 0) return -1;
        for (var index = 0; index < options.Count; index++)
            if (Path.GetFileNameWithoutExtension(options[index].DisplayName)
                .Equals("idle", StringComparison.OrdinalIgnoreCase)) return index;
        for (var index = 0; index < options.Count; index++)
            if (options[index].DisplayName.Contains("idle", StringComparison.OrdinalIgnoreCase) &&
                !options[index].DisplayName.Contains("toidle", StringComparison.OrdinalIgnoreCase) &&
                !options[index].DisplayName.Contains("death", StringComparison.OrdinalIgnoreCase)) return index;
        return 0;
    }

    private static bool IsChampionAnimationPath(string? path, string champion)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var normalized = path.Replace('\\', '/');
        var characterPrefix = $"assets/characters/{champion}/skins/";
        if (!normalized.StartsWith(characterPrefix, StringComparison.OrdinalIgnoreCase)) return false;
        var animationMarker = normalized.IndexOf("/animations/", characterPrefix.Length, StringComparison.OrdinalIgnoreCase);
        if (animationMarker < 0) return false;

        // The dedicated champion viewer should not auto-select animation clips owned by
        // particle props, pets, missiles, or other auxiliary models in the same WAD.
        var ownerPath = normalized[..animationMarker];
        var afterPrefix = ownerPath[characterPrefix.Length..];
        return !afterPrefix.Contains('/');
    }

    private void CancelLoad()
    {
        Activity.Visibility = Visibility.Collapsed;
        _cancellation?.Cancel();
        _cancellation?.Dispose();
        _cancellation = null;
    }

    internal void Shutdown()
    {
        _filterLoad?.Cancel();
        CancelLoad();
        Viewport.Dispose();
    }

    private sealed record ViewerAnimationOption(ChunkInfo Chunk)
    {
        public string DisplayName => Path.GetFileNameWithoutExtension(Chunk.ResolvedPath ?? Chunk.FileName);
    }
}
