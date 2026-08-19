using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.UI.Dispatching;
using QQPlayer.App.Services;
using QQPlayer.Core.Services;
using QQPlayer.Playback;

namespace QQPlayer.App.ViewModels;

/// <summary>Player page state + commands, bound to the floating control bar.</summary>
public partial class PlayerViewModel : ObservableObject
{
    private readonly FlashPlaybackEngine _flashEngine;
    private readonly PlaybackManager _manager;
    private readonly PlaybackQueueService _queue;
    private readonly MediaLibraryService _library;
    private readonly DispatcherQueue _dispatcher;
    private readonly SettingsStore _settingsStore;
    private CancellationTokenSource? _volCts;
    private DateTime _lastPositionUpdate;

    private QQPlayer.Data.Entities.MediaFile? _currentPlayingMedia;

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
    private bool isFlashActive;

    [ObservableProperty]
    private bool isLoading;

    [ObservableProperty]
    private bool hasError;

    [ObservableProperty]
    private string errorMessage = string.Empty;

    [ObservableProperty]
    private bool isEnhancePanelOpen;

    [ObservableProperty]
    private bool isUpscaleEnabled;

    [ObservableProperty]
    private bool isHdrEnabled;

    [ObservableProperty]
    private int interpolationLevel;

    [ObservableProperty]
    private int decodeModeIndex;

    [ObservableProperty]
    private bool isFullscreen;

    [ObservableProperty]
    private bool hasMedia;

    [ObservableProperty]
    private bool canPlayPrevious;

    [ObservableProperty]
    private bool canPlayNext;

    /// <summary>True while the user drags the seek slider (suppresses position feedback).</summary>
    public bool IsScrubbing { get; set; }

    /// <summary>Raised when the user asks for fullscreen toggle.</summary>
    public event Action? FullscreenRequested;
    public event Action? TracksChanged;
    public event Action<QQPlayer.Data.Entities.MediaFile, double>? PlayMediaRequested;

    public bool HasNvidiaGpu { get; }
    public bool InterpolationEngineAvailable => true;
    public string InterpolationEngineName => "mpv 运动插帧";

    [ObservableProperty]
    private int skipBackwardSeconds = 10;

    [ObservableProperty]
    private int skipForwardSeconds = 10;

    [ObservableProperty]
    private string currentSubtitleText = string.Empty;

    [ObservableProperty]
    private bool isSubtitleLookupEnabled = true;

    [ObservableProperty]
    private bool subtitleLookupAutoPause = true;

    [ObservableProperty]
    private int subtitleFontSize = 44;

    public void RefreshSkipSettings()
    {
        var settings = _settingsStore.Load();
        SkipBackwardSeconds = settings.SkipBackwardSeconds > 0 ? settings.SkipBackwardSeconds : 10;
        SkipForwardSeconds = settings.SkipForwardSeconds > 0 ? settings.SkipForwardSeconds : 10;
    }

    public void RefreshSubtitleSettings()
    {
        var settings = _settingsStore.Load();
        IsSubtitleLookupEnabled = settings.EnableSubtitleWordLookup;
        SubtitleLookupAutoPause = settings.SubtitleLookupAutoPause;
        SubtitleFontSize = settings.SubtitleFontSize > 0 ? settings.SubtitleFontSize : 44;
        _manager.SetSubtitleVisibility(!IsSubtitleLookupEnabled);
    }

    partial void OnSubtitleFontSizeChanged(int value)
    {
        var settings = _settingsStore.Load();
        if (settings.SubtitleFontSize != value)
        {
            settings.SubtitleFontSize = value;
            _settingsStore.Save(settings);
        }
    }

    private bool _pausedForLookup;

    public void OnSubtitleHoverStarted()
    {
        if (SubtitleLookupAutoPause && IsPlaying && !IsFlashActive)
        {
            _pausedForLookup = true;
            _manager.Player.Pause();
        }
    }

    public void OnSubtitleHoverEnded()
    {
        if (_pausedForLookup)
        {
            _pausedForLookup = false;
            _manager.Player.Play();
        }
    }

    public ObservableCollection<MediaTrack> AudioTracks { get; } = new();
    public ObservableCollection<MediaTrack> SubtitleTracks { get; } = new();

    public PlayerViewModel(PlaybackManager manager, PlaybackQueueService queue, FlashPlaybackEngine flashEngine,
        MediaLibraryService library, DispatcherQueue dispatcher, SettingsStore settingsStore)
    {
        _manager = manager;
        _queue = queue;
        _flashEngine = flashEngine;
        _library = library;
        _dispatcher = dispatcher;
        _settingsStore = settingsStore;
        HasNvidiaGpu = GpuInfo.HasNvidiaGpu();
        var loadedSettings = settingsStore.Load();
        Volume = loadedSettings.Volume;
        IsMuted = loadedSettings.IsMuted;
        _manager.SetMute(loadedSettings.IsMuted);
        RefreshSkipSettings();
        RefreshSubtitleSettings();

        if (!HasNvidiaGpu)
        {
            manager.Pipeline.UpscaleEnabled = false;
            manager.Pipeline.HdrEnabled = false;
        }
        IsUpscaleEnabled = manager.Pipeline.UpscaleEnabled;
        IsHdrEnabled = manager.Pipeline.HdrEnabled;
        InterpolationLevel = (int)manager.Pipeline.Interpolation;
        DecodeModeIndex = manager.Pipeline.DecodeMode switch
        {
            HwDecMode.Auto => 0,
            HwDecMode.Nvdec => 1,
            HwDecMode.D3d11Va => 2,
            _ => 3
        };

        // MPV Player events
        _manager.PositionChanged += p => _dispatcher.TryEnqueue(() =>
        {
            if (IsFlashActive || IsScrubbing) return;
            var now = DateTime.UtcNow;
            if ((now - _lastPositionUpdate).TotalMilliseconds < 200) return;
            _lastPositionUpdate = now;
            Position = p;
        });
        _manager.DurationChanged += d => _dispatcher.TryEnqueue(() => { if (!IsFlashActive) Duration = d; });
        _manager.SubtitleTextChanged += text => _dispatcher.TryEnqueue(() => { if (!IsFlashActive) CurrentSubtitleText = text; });
        _manager.PauseChanged += paused => _dispatcher.TryEnqueue(() => { if (!IsFlashActive) IsPlaying = !paused; });
        _manager.MediaLoaded += (media, start) =>
        {
            _currentPlayingMedia = media;
            _dispatcher.TryEnqueue(() =>
            {
                IsFlashActive = false;
                IsScrubbing = false;
                CurrentTitle = media.FileName;
                HasMedia = true;
                IsPlaying = true;
                IsLoading = false;
                HasError = false;
                ErrorMessage = string.Empty;
                CurrentSubtitleText = string.Empty;
            });
            _ = RefreshAdjacentAsync(media);
        };
        _manager.PlaybackEnded += (endedMedia, reason) => _dispatcher.TryEnqueue(() =>
        {
            if (IsFlashActive) return;
            IsPlaying = false;
            IsLoading = false;
            CurrentSubtitleText = string.Empty;
            if (reason == PlaybackEndedReason.Stopped)
            {
                _currentPlayingMedia = null;
                HasMedia = false;
                CurrentTitle = null;
                CanPlayPrevious = false;
                CanPlayNext = false;
            }
            else if (reason == PlaybackEndedReason.Failed)
            {
                HasError = true;
                if (string.IsNullOrEmpty(ErrorMessage)) ErrorMessage = "播放失败，无法解码视频或文件不存在";
            }
            else if (reason == PlaybackEndedReason.Completed)
            {
                _ = AutoPlayNextAsync(endedMedia);
            }
        });
        _manager.ErrorOccurred += msg => _dispatcher.TryEnqueue(() =>
        {
            if (!IsFlashActive)
            {
                IsPlaying = false;
                IsLoading = false;
                HasError = true;
                ErrorMessage = string.IsNullOrWhiteSpace(msg) ? "播放发生未知错误" : msg;
            }
        });
        _manager.FileReady += () => _dispatcher.TryEnqueue(() =>
        {
            IsLoading = false;
            HasError = false;
            RefreshTracks();
        });

        // Flash Engine events
        _flashEngine.PositionChanged += p => _dispatcher.TryEnqueue(() =>
        {
            if (!IsFlashActive || IsScrubbing) return;
            var now = DateTime.UtcNow;
            if ((now - _lastPositionUpdate).TotalMilliseconds < 200) return;
            _lastPositionUpdate = now;
            Position = p;
        });
        _flashEngine.DurationChanged += d => _dispatcher.TryEnqueue(() => { if (IsFlashActive) Duration = d; });
        _flashEngine.PauseChanged += paused => _dispatcher.TryEnqueue(() => { if (IsFlashActive) IsPlaying = !paused; });
        _flashEngine.MediaLoaded += (media, start) =>
        {
            _currentPlayingMedia = media;
            _dispatcher.TryEnqueue(() =>
            {
                IsFlashActive = true;
                IsScrubbing = false;
                CurrentTitle = media.FileName;
                HasMedia = true;
                IsPlaying = true;
                IsLoading = false;
                HasError = false;
                ErrorMessage = string.Empty;
            });
            _ = RefreshAdjacentAsync(media);
        };
        _flashEngine.PlaybackEnded += (endedMedia, reason) => _dispatcher.TryEnqueue(() =>
        {
            if (_flashEngine.CurrentMedia is not null && _flashEngine.CurrentMedia.Id != endedMedia.Id)
            {
                return;
            }
            if (!IsFlashActive) return;
            IsPlaying = false;
            IsLoading = false;
            if (reason == PlaybackEndedReason.Stopped)
            {
                _currentPlayingMedia = null;
                IsFlashActive = false;
                HasMedia = false;
                CurrentTitle = null;
                CanPlayPrevious = false;
                CanPlayNext = false;
            }
            else if (reason == PlaybackEndedReason.Failed)
            {
                HasError = true;
                if (string.IsNullOrEmpty(ErrorMessage)) ErrorMessage = "Flash 动画加载失败";
            }
            else if (reason == PlaybackEndedReason.Completed)
            {
                _ = AutoPlayNextAsync(endedMedia);
            }
        });
        _flashEngine.ErrorOccurred += msg => _dispatcher.TryEnqueue(() =>
        {
            if (IsFlashActive)
            {
                IsPlaying = false;
                IsLoading = false;
                HasError = true;
                ErrorMessage = msg;
            }
        });
    }

    private async Task AutoPlayNextAsync(QQPlayer.Data.Entities.MediaFile endedMedia)
    {
        if (endedMedia is null || string.IsNullOrWhiteSpace(endedMedia.Path)) return;
        var settings = _settingsStore.Load();
        if (!settings.AutoPlayNext) return;

        var next = await _library.GetAdjacentMediaAsync(endedMedia, 1);
        if (next is null) return;

        var resume = next.Id > 0 ? await _manager.GetResumePointAsync(next) : null;
        PlayMediaRequested?.Invoke(next, resume ?? 0);
    }

    [RelayCommand]
    private void PlayPause()
    {
        if (!HasMedia) return;
        if (IsFlashActive)
        {
            _flashEngine.TogglePause();
            return;
        }
        if (!IsPlaying && Duration > 0 && Position >= Duration - 1)
        {
            _manager.Seek(0);
        }
        _manager.TogglePause();
    }

    [RelayCommand]
    private void Skip(double seconds)
    {
        if (IsFlashActive) _flashEngine.SeekRelative(seconds);
        else _manager.SeekRelative(seconds);
    }

    [RelayCommand]
    private void SeekTo(double seconds)
    {
        if (seconds < 0 || (Duration > 0 && seconds > Duration)) return;
        if (IsFlashActive) _flashEngine.Seek(seconds);
        else _manager.Seek(seconds);
    }

    [RelayCommand]
    private async Task PlayPreviousAsync()
    {
        var current = _currentPlayingMedia ?? (IsFlashActive ? _flashEngine.CurrentMedia : _manager.CurrentMedia);
        if (current is null) return;
        if (_queue.TryLocate(current))
        {
            var prev = _queue.GetRelative(-1);
            if (prev is not null)
            {
                var resume = prev.Id > 0 ? await _manager.GetResumePointAsync(prev) : null;
                PlayMediaRequested?.Invoke(prev, resume ?? 0);
                return;
            }
        }
        var fallbackPrev = await _library.GetAdjacentMediaAsync(current, -1);
        if (fallbackPrev is null) return;
        var fbResume = fallbackPrev.Id > 0 ? await _manager.GetResumePointAsync(fallbackPrev) : null;
        PlayMediaRequested?.Invoke(fallbackPrev, fbResume ?? 0);
    }

    [RelayCommand]
    private async Task PlayNextAsync()
    {
        var current = _currentPlayingMedia ?? (IsFlashActive ? _flashEngine.CurrentMedia : _manager.CurrentMedia);
        if (current is null) return;
        if (_queue.TryLocate(current))
        {
            var next = _queue.GetRelative(1);
            if (next is not null)
            {
                var resume = next.Id > 0 ? await _manager.GetResumePointAsync(next) : null;
                PlayMediaRequested?.Invoke(next, resume ?? 0);
                return;
            }
        }
        var fallbackNext = await _library.GetAdjacentMediaAsync(current, 1);
        if (fallbackNext is null) return;
        var fbResume = fallbackNext.Id > 0 ? await _manager.GetResumePointAsync(fallbackNext) : null;
        PlayMediaRequested?.Invoke(fallbackNext, fbResume ?? 0);
    }

    [RelayCommand]
    private void SelectAudio(int id) => _manager.Player.SetAudioTrack(id);

    [RelayCommand]
    private void SelectSubtitle(int id) => _manager.Player.SetSubtitleTrack(id <= 0 ? null : id);

    partial void OnVolumeChanged(double value)
    {
        if (IsFlashActive) _flashEngine.SetVolume(value);
        _manager.SetVolume(value);
        _volCts?.Cancel();
        var cts = new CancellationTokenSource();
        _volCts = cts;
        _ = PersistVolumeAsync(value, cts.Token);
    }

    private async Task PersistVolumeAsync(double value, CancellationToken ct)
    {
        try
        {
            await Task.Delay(300, ct);
            var settings = _settingsStore.Load();
            settings.Volume = value;
            _settingsStore.Save(settings);
        }
        catch (OperationCanceledException)
        {
        }
    }

    partial void OnIsMutedChanged(bool value)
    {
        if (IsFlashActive) _flashEngine.SetVolume(value ? 0 : Volume);
        _manager.SetMute(value);
        _volCts?.Cancel();
        var cts = new CancellationTokenSource();
        _volCts = cts;
        _ = PersistMuteAsync(value, cts.Token);
    }

    private async Task PersistMuteAsync(bool value, CancellationToken ct)
    {
        try
        {
            await Task.Delay(300, ct);
            var settings = _settingsStore.Load();
            settings.IsMuted = value;
            _settingsStore.Save(settings);
        }
        catch (OperationCanceledException)
        {
        }
    }

    partial void OnSpeedChanged(double value)
    {
        if (IsFlashActive) _flashEngine.SetSpeed(value);
        else _manager.SetSpeed(value);
    }

    partial void OnIsUpscaleEnabledChanged(bool value)
    {
        if (!HasNvidiaGpu && value)
        {
            IsUpscaleEnabled = false;
            return;
        }
        _manager.Pipeline.UpscaleEnabled = value;
        _manager.Pipeline.ApplyUpscale();
        PersistPipeline();
    }

    partial void OnIsHdrEnabledChanged(bool value)
    {
        if (!HasNvidiaGpu && value)
        {
            IsHdrEnabled = false;
            return;
        }
        _manager.Pipeline.HdrEnabled = value;
        _manager.Pipeline.ApplyHdr();
        PersistPipeline();
    }

    partial void OnInterpolationLevelChanged(int value)
    {
        _manager.Pipeline.Interpolation = (InterpolationLevel)value;
        _manager.Pipeline.ApplyInterpolation();
        PersistPipeline();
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
        PersistPipeline();
    }

    private void PersistPipeline()
    {
        var settings = _settingsStore.Load();
        settings.DecodeMode = DecodeModeIndex switch
        {
            0 => "auto",
            1 => "nvdec",
            2 => "d3d11va",
            _ => "software"
        };
        settings.CompatibilityMode = DecodeModeIndex == 3;
        settings.UpscaleEnabled = IsUpscaleEnabled;
        settings.HdrEnabled = IsHdrEnabled;
        settings.InterpolationLevel = InterpolationLevel;
        _settingsStore.Save(settings);
    }

    [RelayCommand]
    private void ToggleEnhancePanel() => IsEnhancePanelOpen = !IsEnhancePanelOpen;

    [RelayCommand]
    private void ToggleFullscreen() => FullscreenRequested?.Invoke();

    [RelayCommand]
    private void VolumeUp() => Volume = Math.Min(100, Volume + 10);

    [RelayCommand]
    private void VolumeDown() => Volume = Math.Max(0, Volume - 10);

    private void RefreshTracks()
    {
        AudioTracks.Clear();
        SubtitleTracks.Clear();
        foreach (var track in _manager.Player.GetTracks())
        {
            if (track.Type == "audio") AudioTracks.Add(track);
            else if (track.Type == "sub") SubtitleTracks.Add(track);
        }
        TracksChanged?.Invoke();
    }

    private async Task RefreshAdjacentAsync(QQPlayer.Data.Entities.MediaFile? media)
    {
        if (media is null || string.IsNullOrWhiteSpace(media.Path))
        {
            _dispatcher.TryEnqueue(() =>
            {
                CanPlayPrevious = false;
                CanPlayNext = false;
            });
            return;
        }
        var prev = await _library.GetAdjacentMediaAsync(media, -1);
        var next = await _library.GetAdjacentMediaAsync(media, 1);
        _dispatcher.TryEnqueue(() =>
        {
            CanPlayPrevious = prev is not null;
            CanPlayNext = next is not null;
        });
    }
}
