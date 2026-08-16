using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using QQPlayer.Core.Services;
using QQPlayer.Playback;

namespace QQPlayer.App.ViewModels;

/// <summary>Player page state + commands, bound to the floating control bar.</summary>
public partial class PlayerViewModel : ObservableObject
{
    private readonly PlaybackManager _manager;
    private readonly DispatcherQueue _dispatcher;

    [ObservableProperty]
    private string? currentTitle;

    [ObservableProperty]
    private bool isPlaying;

    [ObservableProperty]
    private double position;

    [ObservableProperty]
    private double duration;

    [ObservableProperty]
    private double volume = 100;

    [ObservableProperty]
    private bool isMuted;

    [ObservableProperty]
    private double speed = 1.0;

    [ObservableProperty]
    private bool isEnhancePanelOpen;

    [ObservableProperty]
    private bool isUpscaleEnabled;

    [ObservableProperty]
    private int interpolationLevel;

    [ObservableProperty]
    private int decodeModeIndex;

    [ObservableProperty]
    private bool isFullscreen;

    [ObservableProperty]
    private bool hasMedia;

    /// <summary>True while the user drags the seek slider (suppresses position feedback).</summary>
    public bool IsScrubbing { get; set; }

    /// <summary>Raised when the user asks for fullscreen toggle.</summary>
    public event Action? FullscreenRequested;

    public bool InterpolationEngineAvailable => true; // mpv built-in interpolation is always available
    public string InterpolationEngineName => "mpv 运动插帧";

    private DateTime _lastPositionUpdate;
    private readonly SettingsStore _settingsStore;

    public PlayerViewModel(PlaybackManager manager, DispatcherQueue dispatcher, SettingsStore settingsStore)
    {
        _manager = manager;
        _dispatcher = dispatcher;
        _settingsStore = settingsStore;
        Volume = settingsStore.Load().Volume;

        // Sync UI with the real pipeline state (settings page may have already
        // enabled upscale/interpolation before the player page is created).
        IsUpscaleEnabled = manager.Pipeline.UpscaleEnabled;
        InterpolationLevel = (int)manager.Pipeline.Interpolation;
        DecodeModeIndex = manager.Pipeline.DecodeMode switch
        {
            HwDecMode.Auto => 0,
            HwDecMode.Nvdec => 1,
            HwDecMode.D3d11Va => 2,
            _ => 3
        };

        _manager.PositionChanged += p => _dispatcher.TryEnqueue(() =>
        {
            if (IsScrubbing) return;
            // Throttle to ~5 Hz so the seek slider + time text don't flood the UI thread.
            var now = DateTime.UtcNow;
            if ((now - _lastPositionUpdate).TotalMilliseconds < 200) return;
            _lastPositionUpdate = now;
            Position = p;
        });
        _manager.DurationChanged += d => _dispatcher.TryEnqueue(() => Duration = d);
        _manager.PauseChanged += paused => _dispatcher.TryEnqueue(() => IsPlaying = !paused);
        _manager.MediaLoaded += (media, _) => _dispatcher.TryEnqueue(() =>
        {
            CurrentTitle = media.FileName;
            HasMedia = true;
            IsPlaying = true;
        });
        _manager.PlaybackEnded += (_, _) => _dispatcher.TryEnqueue(() => IsPlaying = false);
        _manager.ErrorOccurred += _ => _dispatcher.TryEnqueue(() => IsPlaying = false);
    }

    // ---------- Commands ----------

    [RelayCommand]
    private void PlayPause()
    {
        if (!HasMedia) return;
        // At the end with keep-open: replay from the start.
        if (!IsPlaying && Duration > 0 && Position >= Duration - 1)
        {
            _manager.Seek(0);
        }
        _manager.TogglePause();
    }

    [RelayCommand]
    private void Skip(double seconds) => _manager.SeekRelative(seconds);

    [RelayCommand]
    private void SeekTo(double seconds)
    {
        if (seconds < 0 || (Duration > 0 && seconds > Duration)) return;
        _manager.Seek(seconds);
    }

    partial void OnVolumeChanged(double value)
    {
        _manager.SetVolume(value);
        var settings = _settingsStore.Load();
        settings.Volume = value;
        _settingsStore.Save(settings);
    }

    partial void OnIsMutedChanged(bool value) => _manager.SetMute(value);

    partial void OnSpeedChanged(double value) => _manager.SetSpeed(value);

    partial void OnIsUpscaleEnabledChanged(bool value)
    {
        _manager.Pipeline.UpscaleEnabled = value;
        _manager.Pipeline.ApplyUpscale();
    }

    partial void OnInterpolationLevelChanged(int value)
    {
        _manager.Pipeline.Interpolation = (InterpolationLevel)value;
        _manager.Pipeline.ApplyInterpolation();
    }

    partial void OnDecodeModeIndexChanged(int value)
    {
        _manager.Pipeline.DecodeMode = value switch
        {
            0 => HwDecMode.Auto,
            1 => HwDecMode.Nvdec,
            2 => HwDecMode.D3d11Va,
            _ => HwDecMode.Software
        };
    }

    [RelayCommand]
    private void ToggleEnhancePanel() => IsEnhancePanelOpen = !IsEnhancePanelOpen;

    [RelayCommand]
    private void ToggleFullscreen() => FullscreenRequested?.Invoke();

    [RelayCommand]
    private void VolumeUp() => Volume = Math.Min(100, Volume + 10);

    [RelayCommand]
    private void VolumeDown() => Volume = Math.Max(0, Volume - 10);
}
