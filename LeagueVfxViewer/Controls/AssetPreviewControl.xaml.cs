using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LeagueVfxViewer.Models;

namespace LeagueVfxViewer.Controls;

public partial class AssetPreviewControl : UserControl
{
    public AssetPreviewControl()
    {
        InitializeComponent();
        ParticleAttachmentCombo.ItemsSource = Enum.GetValues<ParticleAttachment>();
        ParticleAttachmentCombo.SelectedItem = ParticleAttachment.Caster;
        ParticleSpeedCombo.ItemsSource = new[] { "0.25x", "0.5x", "1x", "2x" };
        ParticleSpeedCombo.SelectedIndex = 2;
        AnimationSpeedCombo.ItemsSource = new[] { "0.25x", "0.5x", "1x", "2x" };
        AnimationSpeedCombo.SelectedIndex = 2;
    }

    public void ShowEmpty()
    {
        HidePanels();
        PlaceholderPanel.Visibility = Visibility.Visible;
        PlaceholderTitle.Text = "Select a supported asset";
        PlaceholderMessage.Text = "Texture, mesh, skeleton, animation, and BIN previews appear here.";
        PreviewTypeText.Text = "PREVIEW";
        PreviewPathText.Text = string.Empty;
    }

    public void ShowLoading(string path)
    {
        HidePanels();
        PlaceholderPanel.Visibility = Visibility.Visible;
        PlaceholderTitle.Text = "Loading preview…";
        PlaceholderMessage.Text = "Decompressing and parsing with LeagueToolkit";
        PreviewTypeText.Text = "PREVIEW";
        PreviewPathText.Text = path;
    }

    public void ShowPreview(AssetPreviewData preview)
    {
        HidePanels();
        PreviewPathText.Text = preview.AssetPath;
        PreviewTypeText.Text = preview.Kind.ToDisplayName().ToUpperInvariant();

        switch (preview)
        {
            case TexturePreviewData texture:
                ShowTexture(texture);
                break;
            case MeshPreviewData mesh:
                ShowMesh(mesh);
                break;
            case SkeletonPreviewData skeleton:
                ShowSkeleton(skeleton);
                break;
            case AnimationPreviewData animation:
                ShowAnimation(animation);
                break;
            case BinPreviewData bin:
                ShowBin(bin);
                break;
            case PreviewErrorData error:
                PlaceholderPanel.Visibility = Visibility.Visible;
                PlaceholderTitle.Text = "Preview unavailable";
                PlaceholderMessage.Text = error.Message;
                break;
        }
    }

    private void ShowTexture(TexturePreviewData texture)
    {
        var bitmap = BitmapSource.Create(
            texture.Width,
            texture.Height,
            96,
            96,
            PixelFormats.Bgra32,
            null,
            texture.BgraPixels,
            texture.Width * 4);
        bitmap.Freeze();
        TextureImage.Source = bitmap;
        TextureDimensionsText.Text = $"{texture.Width:N0} × {texture.Height:N0}";
        TextureMipsText.Text = texture.MipCount.ToString("N0");
        TexturePanel.Visibility = Visibility.Visible;
    }

    private void ShowMesh(MeshPreviewData mesh)
    {
        MeshVerticesText.Text = mesh.VertexCount.ToString("N0");
        MeshTrianglesText.Text = mesh.TriangleCount.ToString("N0");
        MeshRangesText.Text = mesh.RangeCount.ToString("N0");
        MeshMaterialsText.Text = mesh.Materials.Distinct(StringComparer.OrdinalIgnoreCase).Count().ToString("N0");
        var size = mesh.BoundsMax - mesh.BoundsMin;
        MeshBoundsText.Text = $"{size.X:0.##} × {size.Y:0.##} × {size.Z:0.##}";

        MeshViewport.SetMesh(mesh);
        MeshPanel.Visibility = Visibility.Visible;
    }

    private void ShowSkeleton(SkeletonPreviewData skeleton)
    {
        SkeletonNameText.Text = string.IsNullOrWhiteSpace(skeleton.Name)
            ? (string.IsNullOrWhiteSpace(skeleton.AssetName) ? "Unnamed rig" : skeleton.AssetName)
            : skeleton.Name;
        SkeletonJointsText.Text = skeleton.JointCount.ToString("N0");
        SkeletonInfluencesText.Text = skeleton.InfluenceCount.ToString("N0");
        SkeletonTree.ItemsSource = skeleton.Roots;
        SkeletonPanel.Visibility = Visibility.Visible;
    }

    private void ShowAnimation(AnimationPreviewData animation)
    {
        AnimationEncodingText.Text = animation.Encoding;
        AnimationDurationText.Text = $"{animation.Duration:0.###} s";
        AnimationFpsText.Text = $"{animation.Fps:0.##} fps";
        AnimationFramesText.Text = animation.EstimatedFrames.ToString("N0");
        AnimationJointsText.Text = animation.AnimatedJointCount == 0 ? "—" : animation.AnimatedJointCount.ToString("N0");
        AnimationFlagsText.Text = animation.Flags;
        if (animation.AnimatedMesh is { } animatedMesh)
        {
            AnimationViewport.SetAnimatedMesh(animatedMesh);
            AnimationCompanionText.Text = $"Skinned preview  |  {System.IO.Path.GetFileName(animatedMesh.MeshPath)}  |  {animatedMesh.JointNames.Count} joints";
            AnimationParticleCombo.ItemsSource = animatedMesh.ParticleSystems;
            AnimationParticleCombo.IsEnabled = animatedMesh.ParticleSystems.Count > 0;
            AnimationParticleCombo.ToolTip = animatedMesh.ParticleSystems.Count > 0
                ? "Particle systems discovered in the matching skin BIN"
                : "No compatible particle systems were decoded from the matching skin BIN";
            AnimationParticleCombo.SelectedIndex = animatedMesh.ParticleSystems.Count > 0 ? 0 : -1;
            AnimationBoneCombo.ItemsSource = animatedMesh.JointNames;
            AnimationBoneCombo.SelectedIndex = animatedMesh.JointNames.Count > 0 ? 0 : -1;
            AnimationViewportPanel.Visibility = Visibility.Visible;
            AnimationPauseButton.Content = "Pause";
        }
        else
        {
            AnimationViewportPanel.Visibility = Visibility.Collapsed;
        }
        AnimationPanel.Visibility = Visibility.Visible;
    }

    private void ShowBin(BinPreviewData bin)
    {
        BinSummaryText.Text = $"{(bin.IsOverride ? "PTCH override" : "PROP bin")}  •  {bin.Objects.Count:N0} objects";
        BinDependenciesText.Text = $"{bin.DependencyCount:N0} dependencies";
        BinObjectList.ItemsSource = bin.Objects;
        BinObjectList.SelectedIndex = bin.Objects.Count > 0 ? 0 : -1;
        ParticleSystemCombo.ItemsSource = bin.ParticleSystems;
        ParticleSystemCombo.SelectedIndex = bin.ParticleSystems.Count > 0 ? 0 : -1;
        ParticlePanel.Visibility = bin.ParticleSystems.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        BinPanel.Visibility = Visibility.Visible;
    }

    private void HidePanels()
    {
        PlaceholderPanel.Visibility = Visibility.Collapsed;
        TexturePanel.Visibility = Visibility.Collapsed;
        MeshPanel.Visibility = Visibility.Collapsed;
        SkeletonPanel.Visibility = Visibility.Collapsed;
        AnimationPanel.Visibility = Visibility.Collapsed;
        AnimationViewportPanel.Visibility = Visibility.Collapsed;
        AnimationParticleCombo.ItemsSource = null;
        AnimationBoneCombo.ItemsSource = null;
        BinPanel.Visibility = Visibility.Collapsed;
        ParticlePanel.Visibility = Visibility.Collapsed;
        TextureImage.Source = null;
        SkeletonTree.ItemsSource = null;
        BinObjectList.ItemsSource = null;
        BinPropertyList.ItemsSource = null;
        MeshViewport.ClearMesh();
        AnimationViewport.ClearMesh();
        AnimationViewport.ClearParticles();
        ParticleViewport.ClearParticles();
    }

    private void BinObjectList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        BinPropertyList.ItemsSource = BinObjectList.SelectedItem is BinObjectPreview item
            ? item.Properties
            : null;
    }

    private void ResetView_Click(object sender, RoutedEventArgs e)
    {
        MeshViewport.ResetView();
    }

    private void ParticleSystemCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var definition = ParticleSystemCombo.SelectedItem as ParticleSystemDefinition;
        ParticleEmitterList.ItemsSource = definition?.Emitters;
        ParticleViewport.SetParticleSystem(definition);
        ParticlePauseButton.Content = "Pause";
        ParticleViewport.SetParticlesPaused(false);
    }

    private void ParticleAttachmentCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (ParticleAttachmentCombo.SelectedItem is ParticleAttachment attachment)
        {
            ParticleViewport.SetParticleAttachment(attachment);
        }
    }

    private void ParticlePauseButton_Click(object sender, RoutedEventArgs e)
    {
        var pause = !Equals(ParticlePauseButton.Content, "Resume");
        ParticleViewport.SetParticlesPaused(pause);
        ParticlePauseButton.Content = pause ? "Resume" : "Pause";
    }

    private void ParticleSpeedCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var speed = ParticleSpeedCombo.SelectedIndex switch { 0 => 0.25f, 1 => 0.5f, 3 => 2f, _ => 1f };
        ParticleViewport.SetParticlePlaybackSpeed(speed);
    }

    private void ParticleRestartButton_Click(object sender, RoutedEventArgs e)
    {
        ParticleViewport.RestartParticles();
        ParticleViewport.SetParticlesPaused(false);
        ParticlePauseButton.Content = "Pause";
    }

    private void AnimationSpeedCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var speed = AnimationSpeedCombo.SelectedIndex switch { 0 => 0.25f, 1 => 0.5f, 3 => 2f, _ => 1f };
        AnimationViewport.SetAnimationPlaybackSpeed(speed);
    }

    private void AnimationPauseButton_Click(object sender, RoutedEventArgs e)
    {
        var pause = !Equals(AnimationPauseButton.Content, "Resume");
        AnimationViewport.SetAnimationPaused(pause);
        AnimationPauseButton.Content = pause ? "Resume" : "Pause";
    }

    private void AnimationRestartButton_Click(object sender, RoutedEventArgs e)
    {
        AnimationViewport.RestartAnimation();
        AnimationViewport.SetAnimationPaused(false);
        AnimationPauseButton.Content = "Pause";
    }

    private void AnimationResetView_Click(object sender, RoutedEventArgs e) => AnimationViewport.ResetView();

    private void AnimationParticleCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        AnimationViewport.SetParticleSystem(AnimationParticleCombo.SelectedItem as ParticleSystemDefinition, resetView: false);
        AnimationViewport.SetParticleAttachment(ParticleAttachment.Caster);
    }

    private void AnimationBoneCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (AnimationBoneCombo.SelectedIndex >= 0)
            AnimationViewport.SetParticleAttachmentJoint(AnimationBoneCombo.SelectedIndex);
    }
}
