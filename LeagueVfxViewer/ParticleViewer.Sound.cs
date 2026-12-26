using System.Windows;
using System.Windows.Controls;
using LeagueVfxViewer.Models;
using LeagueVfxViewer.Services;

namespace LeagueVfxViewer;

public partial class ParticleViewer
{
    private readonly AudioPreviewPlayer _soundPlayer = new();
    private Dictionary<string, ParticleSoundChoice> _soundChoices = [];
    private CancellationTokenSource? _soundScan, _soundLoad;
    private Task<List<AudioClip>>? _soundClips;
    private AudioCatalog? _soundCatalog;
    private AudioClip? _lastClip;
    private byte[]? _lastWave;
    private string? _soundKey;
    private bool _changingSound;

    private void InitializeSound(ViewerPreferences? prefs)
    {
        PlaySound.IsChecked = prefs?.PlayParticleSound == true;
        SoundVolume.Value = Math.Clamp(prefs?.ParticleVolume ?? prefs?.AudioVolume ?? 100, 0, 100);
        _soundChoices = prefs?.ParticleSounds ?? [];
        Viewport.ParticleReplayed += PlayLinkedSound;
        IsVisibleChanged += (_, _) =>
        {
            if (IsVisible)
            {
                if (PlaySound.IsChecked == true && _playing != null && _soundKey == null && !_paused)
                    RestartPlayback();
                return;
            }
            StopSound();
            _soundPlayer.Dispose();
        };
    }

    private void StopSound()
    {
        _soundLoad?.Cancel();
        _soundLoad = null;
        _soundPlayer.Stop();
        Viewport.SetParticlesPaused(_paused);
    }

    private void ClearSound(bool archiveChanged = false)
    {
        StopSound();
        _soundKey = null;
        _changingSound = true;
        SoundEvent.ItemsSource = Variation.ItemsSource = null;
        _changingSound = false;
        SoundStatus.Text = "";
        if (!archiveChanged) return;
        _soundScan?.Cancel();
        _soundScan?.Dispose();
        _soundScan = null;
        _soundClips = null;
        _soundCatalog = null;
        _lastClip = null;
        _lastWave = null;
    }

    private void ToggleSound(object sender, RoutedEventArgs args)
    {
        if (PlaySound.IsChecked != true) ClearSound();
        else if (_playing != null) RestartPlayback();
    }

    private void PopulateSounds(string key, ParticleSystemDefinition system, List<AudioClip> clips)
    {
        var matches = ParticleSound.Match(system, clips);
        _soundChoices.TryGetValue(key, out var saved);
        _changingSound = true;
        try
        {
            SoundEvent.ItemsSource = matches;
            SoundEvent.SelectedItem = matches.FirstOrDefault(m => m.Name == saved?.Event) ?? matches.FirstOrDefault();
            SetVariations(saved?.Clip);
            _soundKey = key;
        }
        finally { _changingSound = false; }
    }

    private void SetVariations(string? saved)
    {
        if (SoundEvent.SelectedItem is not ParticleSound sound)
        {
            Variation.ItemsSource = null;
            return;
        }
        var names = sound.Clips.Select(c => c.Name).ToList();
        if (names.Count > 1) names.Insert(0, "Random");
        Variation.ItemsSource = names;
        Variation.SelectedIndex = saved == null ? 0 : Math.Max(0, names.IndexOf(saved));
    }

    private void SoundEventChanged(object sender, SelectionChangedEventArgs args)
    {
        if (_changingSound || SoundEvent.SelectedItem == null) return;
        _changingSound = true;
        try { SetVariations(null); }
        finally { _changingSound = false; }
        ChooseSound();
    }

    private void VariationChanged(object sender, SelectionChangedEventArgs args)
    {
        if (!_changingSound && Variation.SelectedIndex >= 0) ChooseSound();
    }

    private void ChooseSound()
    {
        if (_soundKey == null || SoundEvent.SelectedItem is not ParticleSound sound) return;
        _soundChoices[_soundKey] = new(sound.Name, Variation.SelectedItem as string);
        RestartPlayback();
    }

    private void SoundVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> args)
    {
        try { _soundPlayer.SetVolume(args.NewValue / 100); }
        catch (System.Runtime.InteropServices.COMException ex) { SoundStatus.Text = ex.Message; }
    }

    private async void PlayLinkedSound()
    {
        StopSound();
        if (PlaySound.IsChecked != true || _playing == null || !IsVisible ||
            Archives.SelectedItem is not ArchiveInfo archive) return;
        var system = _playing;
        // A layer uses its parent system's sound and saved variation.
        if (Hierarchy.SelectedItem is TreeViewItem { Parent: TreeViewItem { Tag: ParticleSystemDefinition owner } }
            && owner.PathHash == system.PathHash) system = owner;
        var key = $"{archive.RelativePath}/{system.PathHash:x8}";
        using var work = new CancellationTokenSource();
        _soundLoad = work;
        // Keep the particle at frame zero while the first clip is decoded.
        Viewport.SetParticlesPaused(true);
        try
        {
            if (_soundClips == null || _soundClips.IsFaulted)
            {
                _soundScan?.Dispose();
                _soundScan = new CancellationTokenSource();
                var token = _soundScan.Token;
                var catalog = _soundCatalog = new AudioCatalog(archive.FullPath, _resolver);
                _soundClips = Task.Run(() => catalog.Scan(token), token);
            }
            if (key != _soundKey)
            {
                SoundStatus.Text = "Matching sound events…";
                var clips = await _soundClips.WaitAsync(work.Token);
                work.Token.ThrowIfCancellationRequested();
                PopulateSounds(key, system, clips);
            }
            if (SoundEvent.SelectedItem is not ParticleSound sound)
            {
                SoundStatus.Text = "No matching sound event.";
                return;
            }
            int index = sound.Clips.Length == 1 ? 0 : Variation.SelectedIndex - 1;
            var clip = sound.Clips[index < 0 ? Random.Shared.Next(sound.Clips.Length) : index];
            if (!ReferenceEquals(clip, _lastClip))
            {
                SoundStatus.Text = $"Decoding {clip.Name}…";
                var catalog = _soundCatalog!;
                var wave = await Task.Run(() => AudioDecoder.DecodeAsync(clip, catalog.Read(clip, work.Token), work.Token), work.Token);
                work.Token.ThrowIfCancellationRequested();
                _lastWave = wave;
                _lastClip = clip;
            }
            SoundStatus.Text = $"{(sound.Direct ? "Linked" : "Inferred")} · {sound.Skin} · {clip.Name}";
            if (!IsVisible) return;
            _soundPlayer.Play(_lastWave!, false, SoundVolume.Value / 100);
            if (_paused) _soundPlayer.SetPaused(true);
        }
        catch (OperationCanceledException) when (work.IsCancellationRequested) { }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            if (!work.IsCancellationRequested) SoundStatus.Text = $"Sound unavailable. {ex.Message}";
        }
        finally
        {
            if (_soundLoad == work)
            {
                _soundLoad = null;
                Viewport.SetParticlesPaused(_paused);
            }
        }
    }
}
