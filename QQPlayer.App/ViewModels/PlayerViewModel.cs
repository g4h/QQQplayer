using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using Microsoft.Extensions.Logging;
using Microsoft.UI.Dispatching;
using QQPlayer.App.Services;
using QQPlayer.Core.Services;
using QQPlayer.Playback;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.Storage.Pickers;
using Windows.Storage.Streams;
using WinRT.Interop;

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
    private readonly SubtitleTranslationService _translator;
    private readonly SubtitleLookahead _lookahead;
    private readonly SubtitleAsrService _asr;
    private CancellationTokenSource? _volCts;
    private CancellationTokenSource? _translateCts;
    private CancellationTokenSource? _prefetchCts;
    private CancellationTokenSource? _asrCts;
    private long _lastPositionDispatchMs = -1000;
    private string _mpvSubtitleText = string.Empty;
    private bool _asrOwnsSubtitle;
    private bool _asrLiveForced;
    private string? _attachedLiveSrt;

    private QQPlayer.Data.Entities.MediaFile? _currentPlayingMedia;
    private int _playGeneration;

    public bool IsPlayerPageActive { get; set; }
    public int PlayGeneration => Volatile.Read(ref _playGeneration);

    public void CancelPendingPlay() => Interlocked.Increment(ref _playGeneration);

    public void PrepareForShutdown()
    {
        IsPlayerPageActive = false;
        CancelPendingPlay();
        StopPrefetchLoop();
        try { _translateCts?.Cancel(); } catch { }
        try { _asrCts?.Cancel(); } catch { }
    }

    public Task EnsureTranslationReadyAsync() => ApplyTranslationEngineAsync();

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

    private bool _isInitialized;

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
    [NotifyPropertyChangedFor(nameof(IsMaxQualityEnabled))]
    private bool isUpscaleEnabled;

    [ObservableProperty]
    private bool isHdrEnabled;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsMaxQualityEnabled))]
    private int interpolationLevel;

    [ObservableProperty]
    private string rifeTargetMode = "60";

    private bool _suppressEnhanceApply;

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
    public event Action? ExitToLibraryRequested;

    public bool HasNvidiaGpu { get; }
    public bool InterpolationEngineAvailable => true;
    public string InterpolationEngineName => "DirectML RIFE / GPU 光流";

    /// <summary>
    /// RTX VSR + DirectML RIFE AI interpolation are both on.
    /// </summary>
    public bool IsMaxQualityEnabled =>
        HasNvidiaGpu
        && IsUpscaleEnabled
        && InterpolationLevel == (int)QQPlayer.Playback.InterpolationLevel.AiRife;

    [ObservableProperty]
    private int skipBackwardSeconds = 10;

    [ObservableProperty]
    private int skipForwardSeconds = 10;

    /// <summary>Large skip (Ctrl+← / Ctrl+→), independent of the default skip step.</summary>
    public int SkipLargeSeconds { get; } = 30;

    /// <summary>Extra large skip (Tab / Shift+Tab), 60 seconds (1 minute).</summary>
    public int SkipExtraLargeSeconds { get; } = 60;

    [ObservableProperty]
    private string currentSubtitleText = string.Empty;

    [ObservableProperty]
    private bool isSubtitleLookupEnabled = true;

    [ObservableProperty]
    private bool subtitleLookupAutoPause = true;

    [ObservableProperty]
    private int subtitleFontSize = 44;

    [ObservableProperty]
    private bool isSubtitleTranslationEnabled;

    [ObservableProperty]
    private string subtitleTranslationModel = SubtitleLlmCatalog.DefaultModelId;

    [ObservableProperty]
    private string currentSubtitleTranslation = string.Empty;

    [ObservableProperty]
    private bool isSubtitleTranslationPending;

    [ObservableProperty]
    private string subtitleTranslationStatus = string.Empty;

    [ObservableProperty]
    private string aspectRatio = "auto";

    [ObservableProperty]
    private int rotation = 0;

    [ObservableProperty]
    private bool isHorizontalFlip;

    [ObservableProperty]
    private bool isVerticalFlip;

    [ObservableProperty]
    private double audioDelay;

    [ObservableProperty]
    private double subtitleDelay;

    [ObservableProperty]
    private bool isAlwaysOnTop;

    [ObservableProperty]
    private bool enableSubtitleAsr;

    [ObservableProperty]
    private string subtitleAsrModel = WhisperAsrCatalog.DefaultModelId;

    [ObservableProperty]
    private string subtitleAsrStatus = string.Empty;

    [ObservableProperty]
    private bool isSubtitleAsrRunning;

    public bool IsSubtitleOverlayActive =>
        HasMedia && !IsFlashActive
        && !string.IsNullOrWhiteSpace(CurrentSubtitleText)
        && (IsSubtitleLookupEnabled || IsSubtitleTranslationEnabled);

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
        IsSubtitleTranslationEnabled = settings.EnableSubtitleTranslation;
        SubtitleTranslationModel = string.IsNullOrWhiteSpace(settings.SubtitleTranslationModel)
            ? SubtitleLlmCatalog.DefaultModelId
            : settings.SubtitleTranslationModel;
        EnableSubtitleAsr = settings.EnableSubtitleAsr;
        SubtitleAsrModel = string.IsNullOrWhiteSpace(settings.SubtitleAsrModel)
            ? WhisperAsrCatalog.DefaultModelId
            : settings.SubtitleAsrModel;
        ApplyNativeSubtitleVisibility();
        NotifyOverlayActive();
        if (IsPlayerPageActive)
        {
            _ = ApplyTranslationEngineAsync();
            if (EnableSubtitleAsr)
                StartAsrLoop();
        }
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

    partial void OnCurrentSubtitleTextChanged(string value)
    {
        NotifyOverlayActive();
        _ = TranslateCurrentSubtitleAsync(value);
    }

    partial void OnHasMediaChanged(bool value) => NotifyOverlayActive();
    partial void OnIsFlashActiveChanged(bool value) => NotifyOverlayActive();
    partial void OnIsSubtitleLookupEnabledChanged(bool value)
    {
        ApplyNativeSubtitleVisibility();
        NotifyOverlayActive();
    }
    partial void OnIsSubtitleTranslationEnabledChanged(bool value)
    {
        ApplyNativeSubtitleVisibility();
        NotifyOverlayActive();
        PersistTranslationEnabled(value);
        if (_isInitialized)
        {
            _ = ApplyTranslationEngineAsync();
            _ = TranslateCurrentSubtitleAsync(CurrentSubtitleText);
        }
    }

    partial void OnEnableSubtitleAsrChanged(bool value)
    {
        ApplyNativeSubtitleVisibility();
        NotifyOverlayActive();
        if (!_isInitialized || !IsPlayerPageActive) return;
        if (value) StartAsrLoop();
        else if (!_asrLiveForced) CancelAsr();
    }

    partial void OnIsSubtitleAsrRunningChanged(bool value) => NotifyOverlayActive();

    private void PersistTranslationEnabled(bool value)
    {
        try
        {
            var settings = _settingsStore.Load();
            if (settings.EnableSubtitleTranslation != value)
            {
                settings.EnableSubtitleTranslation = value;
                _settingsStore.Save(settings);
            }
        }
        catch { }
        try
        {
            if (App.Services.TryResolveExisting<SettingsViewModel>(out var settingsVm)
                && settingsVm is not null && settingsVm.EnableSubtitleTranslation != value)
                settingsVm.EnableSubtitleTranslation = value;
        }
        catch { }
    }
    partial void OnSubtitleTranslationModelChanged(string value)
    {
        if (!_isInitialized) return;
        _ = ApplyTranslationEngineAsync();
        _ = TranslateCurrentSubtitleAsync(CurrentSubtitleText);
    }

    private void NotifyOverlayActive() => OnPropertyChanged(nameof(IsSubtitleOverlayActive));

    private void RunOnUi(Action action)
    {
        if (_dispatcher.HasThreadAccess) action();
        else _dispatcher.TryEnqueue(() => action());
    }

    private void ApplyNativeSubtitleVisibility() =>
        _manager.SetSubtitleVisibility(!(IsSubtitleLookupEnabled || IsSubtitleTranslationEnabled));

    private void DisableTranslationSetting()
    {
        IsSubtitleTranslationEnabled = false;
        try
        {
            var settings = _settingsStore.Load();
            settings.EnableSubtitleTranslation = false;
            _settingsStore.Save(settings);
        }
        catch { }
        try
        {
            if (App.Services.TryResolveExisting<SettingsViewModel>(out var settingsVm) && settingsVm is not null)
                settingsVm.EnableSubtitleTranslation = false;
        }
        catch { }
        SubtitleTranslationStatus = _translator.Status;
    }

    private async Task ApplyTranslationEngineAsync()
    {
        if (!IsSubtitleTranslationEnabled)
        {
            _translateCts?.Cancel();
            StopPrefetchLoop();
            CurrentSubtitleTranslation = string.Empty;
            IsSubtitleTranslationPending = false;
            _translator.Unload();
            _lookahead.Reset();
            SubtitleTranslationStatus = _translator.Status;
            return;
        }

        RunOnUi(() => SubtitleTranslationStatus = "正在准备模型…");
        try
        {
            await _translator.EnsureReadyAsync(SubtitleTranslationModel);
        }
        catch (OperationCanceledException)
        {
            RunOnUi(DisableTranslationSetting);
            return;
        }
        catch (Exception)
        {
            RunOnUi(() => SubtitleTranslationStatus = "模型加载失败");
            return;
        }

        if (_translator.LastPrepareDeferred)
        {
            RunOnUi(() => SubtitleTranslationStatus = _translator.Status);
            return;
        }
        if (_translator.LastPrepareCancelled || !_translator.IsModelReady)
        {
            RunOnUi(() =>
            {
                if (_translator.LastPrepareCancelled)
                    DisableTranslationSetting();
                SubtitleTranslationStatus = _translator.Status;
            });
            return;
        }
        RunOnUi(() => SubtitleTranslationStatus = _translator.Status);
        RestartPrefetchLoop();
    }

    private async Task TranslateCurrentSubtitleAsync(string? source)
    {
        if (!IsSubtitleTranslationEnabled || IsFlashActive)
        {
            _translateCts?.Cancel();
            CurrentSubtitleTranslation = string.Empty;
            IsSubtitleTranslationPending = false;
            return;
        }
        if (source is not null && source.StartsWith("🎤", StringComparison.Ordinal))
        {
            CurrentSubtitleTranslation = string.Empty;
            IsSubtitleTranslationPending = false;
            return;
        }

        if (!SubtitleTranslationService.ShouldTranslate(source, out _))
        {
            _translateCts?.Cancel();
            CurrentSubtitleTranslation = string.Empty;
            IsSubtitleTranslationPending = false;
            EnsurePrefetchLoop();
            return;
        }

        if (_translator.TryGetCached(source ?? string.Empty, SubtitleTranslationModel, out var cached))
        {
            CurrentSubtitleTranslation = cached;
            IsSubtitleTranslationPending = false;
            EnsurePrefetchLoop();
            var ahead = CollectUpcomingNow(source);
            if (ahead.Count > 0)
                _ = _translator.PrefetchAsync(ahead, SubtitleTranslationModel, CancellationToken.None);
            return;
        }

        _translateCts?.Cancel();
        var cts = new CancellationTokenSource();
        _translateCts = cts;
        var inflight = _translator.IsInflight(source ?? string.Empty, SubtitleTranslationModel);
        CurrentSubtitleTranslation = string.Empty;
        IsSubtitleTranslationPending = false;
        EnsurePrefetchLoop();
        var upcoming = CollectUpcomingNow(source);
        if (!inflight)
        {
            _ = ShowPendingIfSlowAsync(cts);
        }
        try
        {
            var translated = await _translator.TranslateWithContextAsync(
                source ?? string.Empty, upcoming, SubtitleTranslationModel, cts.Token);
            if (cts.IsCancellationRequested) return;
            if (upcoming.Count > 0)
                _ = _translator.PrefetchAsync(upcoming, SubtitleTranslationModel, CancellationToken.None);
            RunOnUi(() =>
            {
                if (cts.IsCancellationRequested) return;
                if (!string.IsNullOrWhiteSpace(translated))
                    CurrentSubtitleTranslation = translated;
                else if (!_translator.IsModelReady && !string.IsNullOrWhiteSpace(_translator.Status))
                    CurrentSubtitleTranslation = _translator.Status;
                else
                    CurrentSubtitleTranslation = string.Empty;
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
            if (!cts.IsCancellationRequested)
            {
                RunOnUi(() =>
                {
                    if (cts.IsCancellationRequested) return;
                    CurrentSubtitleTranslation = _translator.IsModelReady
                        ? string.Empty
                        : (_translator.Status ?? string.Empty);
                });
            }
        }
        finally
        {
            RunOnUi(() =>
            {
                if (ReferenceEquals(_translateCts, cts))
                    IsSubtitleTranslationPending = false;
            });
        }
    }

    private IReadOnlyList<string> CollectUpcomingNow(string? currentText)
        => CollectUpcomingFast(
            currentText, SubtitleBatchFormat.PrefetchMaxCues, SubtitleBatchFormat.PrefetchHorizonSeconds);

    private IReadOnlyList<string> CollectUpcomingFast(string? currentText, int count, double maxAheadSeconds = 0)
    {
        try
        {
            var pos = _manager.Player.Position ?? Position;
            if (_asrOwnsSubtitle || EnableSubtitleAsr || _asrLiveForced)
            {
                var live = _asr.GetLiveUpcoming(pos, count);
                if (live.Count > 0) return live;
            }
            var media = _currentPlayingMedia;
            if (media is null || string.IsNullOrWhiteSpace(media.Path) || count <= 0)
                return Array.Empty<string>();
            var source = _manager.Player.GetSelectedSubtitleSource();
            return _lookahead.CollectUpcomingFast(
                media.Path, source.ExternalFile, pos, currentText, count, maxAheadSeconds);
        }
        catch
        {
            return Array.Empty<string>();
        }
    }

    private async Task ShowPendingIfSlowAsync(CancellationTokenSource cts)
    {
        try
        {
            await Task.Delay(800, cts.Token).ConfigureAwait(false);
            RunOnUi(() =>
            {
                if (!ReferenceEquals(_translateCts, cts) || cts.IsCancellationRequested) return;
                if (string.IsNullOrWhiteSpace(CurrentSubtitleTranslation))
                    IsSubtitleTranslationPending = true;
            });
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void EnsurePrefetchLoop()
    {
        if (_prefetchCts is { IsCancellationRequested: false }) return;
        RestartPrefetchLoop();
    }

    private void StopPrefetchLoop()
    {
        try { _prefetchCts?.Cancel(); } catch { }
        _prefetchCts = null;
    }

    private void RestartPrefetchLoop()
    {
        StopPrefetchLoop();
        if (!IsSubtitleTranslationEnabled || IsFlashActive) return;
        var cts = new CancellationTokenSource();
        _prefetchCts = cts;
        _ = PrefetchLoopAsync(cts.Token);
    }

    private async Task PrefetchLoopAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested && !_translator.IsModelReady)
                await Task.Delay(250, ct).ConfigureAwait(false);

            while (!ct.IsCancellationRequested)
            {
                var media = _currentPlayingMedia;
                if (media is null || string.IsNullOrWhiteSpace(media.Path) || !_translator.IsModelReady)
                {
                    await Task.Delay(400, ct).ConfigureAwait(false);
                    continue;
                }

                var upcoming = CollectUpcomingFast(
                    CurrentSubtitleText,
                    SubtitleBatchFormat.PrefetchMaxCues,
                    SubtitleBatchFormat.PrefetchHorizonSeconds);
                if (upcoming.Count == 0)
                {
                    var source = _manager.Player.GetSelectedSubtitleSource();
                    var pos = _manager.Player.Position ?? Position;
                    upcoming = await _lookahead.CollectUpcomingAsync(
                        media.Path,
                        source.Sid,
                        source.ExternalFile,
                        pos,
                        CurrentSubtitleText,
                        SubtitleBatchFormat.PrefetchMaxCues,
                        SubtitleBatchFormat.PrefetchHorizonSeconds,
                        ct).ConfigureAwait(false);
                }

                if (upcoming.Count == 0)
                {
                    await Task.Delay(900, ct).ConfigureAwait(false);
                    continue;
                }

                if (!_translator.HasUncached(upcoming, SubtitleTranslationModel))
                {
                    await Task.Delay(1000, ct).ConfigureAwait(false);
                    continue;
                }

                await _translator.PrefetchAsync(upcoming, SubtitleTranslationModel, ct)
                    .ConfigureAwait(false);
                await Task.Delay(300, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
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
        MediaLibraryService library, DispatcherQueue dispatcher, SettingsStore settingsStore,
        SubtitleTranslationService translator, SubtitleLookahead lookahead, SubtitleAsrService asr)
    {
        _manager = manager;
        _queue = queue;
        _flashEngine = flashEngine;
        _library = library;
        _dispatcher = dispatcher;
        _settingsStore = settingsStore;
        _translator = translator;
        _lookahead = lookahead;
        _asr = asr;
        _translator.StatusChanged += () => _dispatcher.TryEnqueue(() =>
            SubtitleTranslationStatus = _translator.Status);
        _asr.StatusChanged += () => _dispatcher.TryEnqueue(() =>
            SubtitleAsrStatus = _asr.Status);
        _asr.CuesChanged += () => _dispatcher.TryEnqueue(ApplyLiveAsrText);
        _asr.LiveSrtUpdated += path => _dispatcher.TryEnqueue(() => AttachOrReloadLiveSrt(path));
        HasNvidiaGpu = GpuInfo.HasNvidiaGpu();
        var loadedSettings = settingsStore.Load();
        Volume = loadedSettings.Volume;
        IsMuted = loadedSettings.IsMuted;
        _manager.SetMute(loadedSettings.IsMuted);
        RefreshSkipSettings();
        IsPlayerPageActive = false;
        RefreshSubtitleSettings();

        if (!HasNvidiaGpu)
        {
            manager.Pipeline.UpscaleEnabled = false;
            manager.Pipeline.HdrEnabled = false;
        }
        _suppressEnhanceApply = true;
        IsUpscaleEnabled = HasNvidiaGpu && loadedSettings.UpscaleEnabled;
        IsHdrEnabled = HasNvidiaGpu && loadedSettings.HdrEnabled;
        InterpolationLevel = Math.Clamp(loadedSettings.InterpolationLevel, 0, 4);
        RifeTargetMode = string.IsNullOrEmpty(loadedSettings.RifeTargetMode) ? "60" : loadedSettings.RifeTargetMode;
        manager.Pipeline.UpscaleEnabled = IsUpscaleEnabled;
        manager.Pipeline.HdrEnabled = IsHdrEnabled;
        manager.Pipeline.Interpolation = (QQPlayer.Playback.InterpolationLevel)InterpolationLevel;
        manager.Pipeline.RifeEngine.TargetMode = RifeTargetMode;
        manager.Pipeline.RifeEngine.Model = loadedSettings.RifeModel;
        manager.Pipeline.RifeEngine.UseFp16 = loadedSettings.RifeFp16;
        manager.Pipeline.RifeEngine.GpuDeviceId = loadedSettings.RifeGpuId;
        DecodeModeIndex = manager.Pipeline.DecodeMode switch
        {
            HwDecMode.Auto => 0,
            HwDecMode.Nvdec => 1,
            HwDecMode.D3d11Va => 2,
            _ => 3
        };
        _suppressEnhanceApply = false;

        // MPV Player events
        _manager.PositionChanged += p =>
        {
            if (IsFlashActive || IsScrubbing || !ShouldDispatchPosition()) return;
            _dispatcher.TryEnqueue(() =>
            {
                if (IsFlashActive || IsScrubbing) return;
                Position = p;
                if (string.IsNullOrWhiteSpace(_mpvSubtitleText) &&
                    (_asrOwnsSubtitle || _asrLiveForced || EnableSubtitleAsr))
                    ApplyLiveAsrText();
            });
        };
        _manager.DurationChanged += d => _dispatcher.TryEnqueue(() => { if (!IsFlashActive) Duration = d; });
        _manager.SubtitleTextChanged += text => _dispatcher.TryEnqueue(() =>
        {
            if (IsFlashActive) return;
            _mpvSubtitleText = text ?? string.Empty;
            if (!string.IsNullOrWhiteSpace(_mpvSubtitleText))
            {
                CurrentSubtitleText = _mpvSubtitleText;
                return;
            }
            ApplyLiveAsrText();
        });
        _manager.PauseChanged += paused => _dispatcher.TryEnqueue(() => { if (!IsFlashActive) IsPlaying = !paused; });
        _manager.MediaLoaded += (media, start) =>
        {
            _currentPlayingMedia = media;
            StopAsrSession();
            _mpvSubtitleText = string.Empty;
            _asrOwnsSubtitle = false;
            _attachedLiveSrt = null;
            _asr.ResetLive(media.Path);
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
                CurrentSubtitleTranslation = string.Empty;
                NotifyOverlayActive();
            });
            _lookahead.Reset();
            RestartPrefetchLoop();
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
                StopPrefetchLoop();
                _lookahead.Reset();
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
            RestartPrefetchLoop();
            StartAsrLoop();
            if (_currentPlayingMedia is { Id: > 0 } readyMedia
                && (readyMedia.Duration is null or <= 0 || readyMedia.Width is null or <= 0))
            {
                _ = BackfillMediaMetadataAsync(readyMedia);
            }
        });

        // Flash Engine events
        _flashEngine.PositionChanged += p =>
        {
            if (!IsFlashActive || IsScrubbing || !ShouldDispatchPosition()) return;
            _dispatcher.TryEnqueue(() =>
            {
                if (!IsFlashActive || IsScrubbing) return;
                Position = p;
            });
        };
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
            StopPrefetchLoop();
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
        _isInitialized = true;
    }

    private async Task AutoPlayNextAsync(QQPlayer.Data.Entities.MediaFile endedMedia)
    {
        if (endedMedia is null || string.IsNullOrWhiteSpace(endedMedia.Path)) return;
        if (!IsPlayerPageActive) return;
        var generation = PlayGeneration;
        var settings = _settingsStore.Load();
        if (!settings.AutoPlayNext)
        {
            ExitToLibraryRequested?.Invoke();
            return;
        }

        QQPlayer.Data.Entities.MediaFile? next = null;
        if (_queue.TryLocate(endedMedia))
            next = _queue.GetRelative(1);
        next ??= await _library.GetAdjacentMediaAsync(endedMedia, 1);
        if (next is null)
        {
            ExitToLibraryRequested?.Invoke();
            return;
        }
        if (!IsPlayerPageActive || generation != PlayGeneration) return;

        var resume = (next.Id > 0 || !string.IsNullOrEmpty(next.ExternalId)) ? await _manager.GetResumePointAsync(next) : null;
        if (!IsPlayerPageActive || generation != PlayGeneration) return;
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
                var resume = (prev.Id > 0 || !string.IsNullOrEmpty(prev.ExternalId)) ? await _manager.GetResumePointAsync(prev) : null;
                PlayMediaRequested?.Invoke(prev, resume ?? 0);
                return;
            }
        }
        var fallbackPrev = await _library.GetAdjacentMediaAsync(current, -1);
        if (fallbackPrev is null) return;
        var fbResume = (fallbackPrev.Id > 0 || !string.IsNullOrEmpty(fallbackPrev.ExternalId)) ? await _manager.GetResumePointAsync(fallbackPrev) : null;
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
                var resume = (next.Id > 0 || !string.IsNullOrEmpty(next.ExternalId)) ? await _manager.GetResumePointAsync(next) : null;
                PlayMediaRequested?.Invoke(next, resume ?? 0);
                return;
            }
        }
        var fallbackNext = await _library.GetAdjacentMediaAsync(current, 1);
        if (fallbackNext is null) return;
        var fbResume = (fallbackNext.Id > 0 || !string.IsNullOrEmpty(fallbackNext.ExternalId)) ? await _manager.GetResumePointAsync(fallbackNext) : null;
        PlayMediaRequested?.Invoke(fallbackNext, fbResume ?? 0);
    }

    [RelayCommand]
    private void SelectAudio(int id) => _manager.Player.SetAudioTrack(id);

    [RelayCommand]
    private void SelectSubtitle(int id)
    {
        _manager.Player.SetSubtitleTrack(id <= 0 ? null : id);
        _lookahead.Reset();
        RestartPrefetchLoop();
        _ = TranslateCurrentSubtitleAsync(CurrentSubtitleText);
    }

    partial void OnVolumeChanged(double value)
    {
        if (IsFlashActive) _flashEngine.SetVolume(value);
        _manager.SetVolume(value);
        if (_isInitialized)
        {
            _manager.ShowVolumeOsd(value);
        }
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
        if (_isInitialized)
        {
            _manager.ShowVolumeOsd(value ? 0 : Volume);
        }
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
        if (_suppressEnhanceApply) return;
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
        if (_suppressEnhanceApply) return;
        _manager.Pipeline.ApplyHdr();
        PersistPipeline();
    }

    partial void OnInterpolationLevelChanged(int value)
    {
        _manager.Pipeline.Interpolation = (InterpolationLevel)value;
        if (_suppressEnhanceApply) return;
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
        if (_suppressEnhanceApply) return;
        _manager.Pipeline.ApplyDecodeMode();
        PersistPipeline();
    }

    public void SyncEnhanceFromSettings(bool upscale, bool hdr, int interpolation, int? decodeModeIndex = null, string? rifeTargetMode = null)
    {
        _suppressEnhanceApply = true;
        IsUpscaleEnabled = upscale;
        IsHdrEnabled = hdr;
        InterpolationLevel = interpolation;
        if (decodeModeIndex.HasValue)
            DecodeModeIndex = decodeModeIndex.Value;
        if (!string.IsNullOrEmpty(rifeTargetMode))
            RifeTargetMode = rifeTargetMode;
        _suppressEnhanceApply = false;
    }

    /// <summary>
    /// One-click max quality: RTX VSR + DirectML RIFE AI interpolation.
    /// Disabling turns both off.
    /// </summary>
    public void SetMaxQualityEnabled(bool enabled)
    {
        if (!HasNvidiaGpu) return;
        if (enabled == IsMaxQualityEnabled) return;

        _suppressEnhanceApply = true;
        if (enabled)
        {
            IsUpscaleEnabled = true;
            InterpolationLevel = (int)QQPlayer.Playback.InterpolationLevel.AiRife;
            _manager.Pipeline.RifeEngine.TargetMode = string.IsNullOrEmpty(RifeTargetMode) ? "60" : RifeTargetMode;
        }
        else
        {
            IsUpscaleEnabled = false;
            InterpolationLevel = (int)QQPlayer.Playback.InterpolationLevel.Off;
        }
        _suppressEnhanceApply = false;
        _manager.Pipeline.ApplyAll();
        PersistPipeline();

        var text = enabled
            ? "⚡ 一键最强画质: 已开启 (超分 + RIFE AI 插帧)"
            : "⚡ 一键最强画质: 已关闭";
        _manager.Player.Instance.TryCommand("show-text", text, "2000");
    }

    public void ToggleMaxQuality() => SetMaxQualityEnabled(!IsMaxQualityEnabled);

    public void SetRifeTargetMode(string mode)
    {
        RifeTargetMode = mode;
        _manager.Pipeline.RifeEngine.TargetMode = mode;
        if (InterpolationLevel == (int)QQPlayer.Playback.InterpolationLevel.AiRife)
        {
            _manager.Pipeline.ApplyInterpolation();
            PersistPipeline();
            return;
        }

        InterpolationLevel = (int)QQPlayer.Playback.InterpolationLevel.AiRife;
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
        settings.RifeTargetMode = RifeTargetMode;
        _settingsStore.Save(settings);

        try
        {
            App.Services.Resolve<SettingsViewModel>()
                ?.SyncEnhanceFromPlayer(IsUpscaleEnabled, IsHdrEnabled, InterpolationLevel, DecodeModeIndex, RifeTargetMode);
        }
        catch { }
    }

    [RelayCommand]
    private void ToggleEnhancePanel() => IsEnhancePanelOpen = !IsEnhancePanelOpen;

    [RelayCommand]
    private void ToggleFullscreen() => FullscreenRequested?.Invoke();

    [RelayCommand]
    private void VolumeUp() => Volume = Math.Min(100, Volume + 5);

    [RelayCommand]
    private void VolumeDown() => Volume = Math.Max(0, Volume - 5);

    public QQPlayer.Data.Entities.MediaFile? CurrentPlayingMedia => _currentPlayingMedia ?? (IsFlashActive ? _flashEngine.CurrentMedia : _manager.CurrentMedia);
    public PlaybackManager Manager => _manager;

    public void SetAspectRatio(string ratio)
    {
        AspectRatio = ratio;
        if (!IsFlashActive)
        {
            _manager.SetAspectRatio(ratio);
        }
    }

    public void SetRotation(int degrees)
    {
        Rotation = degrees % 360;
        if (!IsFlashActive)
        {
            _manager.SetRotation(Rotation);
        }
    }

    public void ToggleHorizontalFlip()
    {
        IsHorizontalFlip = !IsHorizontalFlip;
        if (!IsFlashActive)
        {
            _manager.SetHorizontalFlip(IsHorizontalFlip);
        }
    }

    public void ToggleVerticalFlip()
    {
        IsVerticalFlip = !IsVerticalFlip;
        if (!IsFlashActive)
        {
            _manager.SetVerticalFlip(IsVerticalFlip);
        }
    }

    public void AdjustAudioDelay(double delta)
    {
        if (IsFlashActive) return;
        AudioDelay = _manager.AdjustAudioDelay(delta);
    }

    public void ResetAudioDelay()
    {
        if (IsFlashActive) return;
        _manager.Player.SetAudioDelay(0);
        AudioDelay = 0;
        _manager.Player.Instance.TryCommand("show-text", "🔊 音频同步已重置 (0.00s)", "1500");
    }

    public void AdjustSubtitleDelay(double delta)
    {
        if (IsFlashActive) return;
        SubtitleDelay = _manager.AdjustSubtitleDelay(delta);
    }

    public void ResetSubtitleDelay()
    {
        if (IsFlashActive) return;
        _manager.Player.SetSubtitleDelay(0);
        SubtitleDelay = 0;
        _manager.Player.Instance.TryCommand("show-text", "💬 字幕同步已重置 (0.00s)", "1500");
    }

    public void StepFrame(bool forward)
    {
        if (IsFlashActive) return;
        _manager.StepFrame(forward);
    }

    public void Replay()
    {
        if (IsFlashActive)
        {
            _flashEngine.Seek(0);
            _flashEngine.Play();
        }
        else
        {
            _manager.Seek(0);
            _manager.Play();
        }
    }

    public void SpeedUp()
    {
        var current = Speed;
        var next = Math.Round(Math.Min(4.0, current + 0.1), 1);
        Speed = next;
        if (!IsFlashActive)
            _manager.Player.Instance.TryCommand("show-text", $"⏩ 播放倍速: {next:0.0}x", "1500");
    }

    public void SpeedDown()
    {
        var current = Speed;
        var next = Math.Round(Math.Max(0.25, current - 0.1), 2);
        Speed = next;
        if (!IsFlashActive)
            _manager.Player.Instance.TryCommand("show-text", $"⏪ 播放倍速: {next:0.0}x", "1500");
    }

    public void ResetSpeed()
    {
        Speed = 1.0;
        if (!IsFlashActive)
            _manager.Player.Instance.TryCommand("show-text", "▶️ 正常倍速: 1.0x", "1500");
    }

    public void CycleAudioTrack()
    {
        if (IsFlashActive) return;
        _manager.Player.Instance.TryCommand("cycle", "aid");
    }

    public void CycleSubtitleTrack()
    {
        if (IsFlashActive) return;
        _manager.Player.Instance.TryCommand("cycle", "sid");
    }

    public void ToggleSubtitleVisibility()
    {
        if (IsFlashActive) return;
        _manager.Player.Instance.TryCommand("cycle", "sub-visibility");
    }

    public void ToggleAiSubtitleTranslation()
    {
        IsSubtitleTranslationEnabled = !IsSubtitleTranslationEnabled;
        if (!IsFlashActive)
            _manager.Player.Instance.TryCommand("show-text", IsSubtitleTranslationEnabled ? "🌐 AI字幕翻译: 开启" : "🌐 AI字幕翻译: 关闭", "1500");
    }

    public void AdjustSubtitleFontSize(int delta)
    {
        var current = SubtitleFontSize;
        var newSize = Math.Clamp(current + delta, 20, 100);
        SubtitleFontSize = newSize;
        var s = _settingsStore.Load();
        s.SubtitleFontSize = newSize;
        _settingsStore.Save(s);
        if (!IsFlashActive)
            _manager.Player.Instance.TryCommand("show-text", $"🔤 字幕字号: {newSize}px", "1500");
    }

    public void RotateVideo()
    {
        var nextRotation = (Rotation + 90) % 360;
        SetRotation(nextRotation);
        if (!IsFlashActive)
            _manager.Player.Instance.TryCommand("show-text", $"🔄 画面旋转: {nextRotation}°", "1500");
    }

    public void CycleAspectRatio()
    {
        var ratios = new[] { "auto", "16:9", "4:3", "2.35:1", "fill" };
        var idx = Array.IndexOf(ratios, AspectRatio);
        var nextRatio = ratios[(idx + 1) % ratios.Length];
        SetAspectRatio(nextRatio);
        if (!IsFlashActive)
            _manager.Player.Instance.TryCommand("show-text", $"📐 画面比例: {nextRatio}", "1500");
    }

    public async Task<string?> CaptureScreenshotAsync(bool copyToClipboard = false)
    {
        if (!HasMedia || IsFlashActive) return null;
        var filePath = _manager.TakeScreenshot();
        if (string.IsNullOrEmpty(filePath) || !File.Exists(filePath)) return null;

        if (copyToClipboard)
        {
            try
            {
                var file = await StorageFile.GetFileFromPathAsync(filePath);
                var dp = new DataPackage();
                dp.SetBitmap(RandomAccessStreamReference.CreateFromFile(file));
                Clipboard.SetContent(dp);
                _manager.Player.Instance.TryCommand("show-text", "📋 截图已成功复制到剪贴板", "2000");
            }
            catch (Exception ex)
            {
                App.Logger?.LogWarning(ex, "Failed to copy screenshot to clipboard");
            }
        }
        return filePath;
    }

    public async Task SaveScreenshotAsAsync()
    {
        if (!HasMedia || IsFlashActive) return;
        var picker = new FileSavePicker
        {
            SuggestedStartLocation = PickerLocationId.PicturesLibrary,
            SuggestedFileName = $"Screenshot_{DateTime.Now:yyyyMMdd_HHmmss}.png"
        };
        picker.FileTypeChoices.Add("PNG 图像 (*.png)", new List<string> { ".png" });
        picker.FileTypeChoices.Add("JPEG 图像 (*.jpg)", new List<string> { ".jpg" });
        if (MainWindow.Instance is { Hwnd: var hwnd } && hwnd != IntPtr.Zero)
            InitializeWithWindow.Initialize(picker, hwnd);
        var file = await picker.PickSaveFileAsync();
        if (file is not null)
        {
            _manager.Screenshot(file.Path);
            _manager.Player.Instance.TryCommand("show-text", $"📷 截图已保存至: {file.Name}", "2000");
        }
    }

    public Task GenerateSubtitlesAsync() => StartAsrLoop(force: true);

    public Task GenerateFullSubtitlesAsync() => GenerateSubtitlesCoreAsync(force: true);

    private void StartAsrLoop() => StartAsrLoop(force: false);

    private Task StartAsrLoop(bool force)
    {
        if (IsFlashActive || !HasMedia) return Task.CompletedTask;
        if (!force && !EnableSubtitleAsr) return Task.CompletedTask;
        if (_asrCts is { IsCancellationRequested: false } && IsSubtitleAsrRunning)
            return Task.CompletedTask;

        var media = _currentPlayingMedia ?? _manager.CurrentMedia;
        var modelId = string.IsNullOrWhiteSpace(SubtitleAsrModel)
            ? WhisperAsrCatalog.DefaultModelId
            : SubtitleAsrModel;
        if (media is not null && _asr.TryGetCachedSrt(media.Path, modelId, out var cached))
        {
            AttachGeneratedSubtitle(cached);
            SubtitleAsrStatus = "已载入识别字幕";
            _manager.Player.Instance.TryCommand("show-text", "🎤 已载入整部识别字幕", "2000");
            return Task.CompletedTask;
        }

        CancelAsr();
        _asrLiveForced = force;
        var cts = new CancellationTokenSource();
        _asrCts = cts;
        IsSubtitleAsrRunning = true;
        SubtitleAsrStatus = "正在跟播识别…";
        NotifyOverlayActive();
        _manager.Player.Instance.TryCommand("show-text", "🎤 跟播识别已开始", "2000");
        _ = RunAsrLoopAsync(cts.Token);
        return Task.CompletedTask;
    }

    private void ApplyLiveAsrText()
    {
        if (!EnableSubtitleAsr && !_asrLiveForced && !_asrOwnsSubtitle && !IsSubtitleAsrRunning)
            return;
        var text = _asr.GetLiveTextAt(_manager.Player.Position ?? Position);
        if (string.IsNullOrWhiteSpace(text))
            return;
        _asrOwnsSubtitle = true;
        ApplyNativeSubtitleVisibility();
        if (!string.Equals(CurrentSubtitleText, text, StringComparison.Ordinal))
            CurrentSubtitleText = text;
        NotifyOverlayActive();
    }

    private async Task RunAsrLoopAsync(CancellationToken ct)
    {
        var lastShownStatus = "";
        string? readyModelId = null;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var media = _currentPlayingMedia ?? _manager.CurrentMedia;
                if (media is null || string.IsNullOrWhiteSpace(media.Path) || IsFlashActive)
                {
                    await Task.Delay(400, ct).ConfigureAwait(false);
                    continue;
                }
                if (!EnableSubtitleAsr && !_asrLiveForced)
                    break;

                var modelId = string.IsNullOrWhiteSpace(SubtitleAsrModel)
                    ? WhisperAsrCatalog.DefaultModelId
                    : SubtitleAsrModel;
                if (!string.Equals(readyModelId, modelId, StringComparison.OrdinalIgnoreCase))
                {
                    var modelPath = await _asr.EnsureModelReadyAsync(modelId, ct).ConfigureAwait(false);
                    if (modelPath is null)
                    {
                        if (_asr.LastDownloadDeclined)
                        {
                            RunOnUi(() => SubtitleAsrStatus = _asr.Status);
                            break;
                        }
                        await Task.Delay(800, ct).ConfigureAwait(false);
                        continue;
                    }
                    readyModelId = modelId;
                }

                var pos = _manager.Player.Position ?? Position;
                var index = SubtitleAsrService.LiveWindowIndex(pos);
                IReadOnlyList<string>? headers = media.Path.StartsWith("http", StringComparison.OrdinalIgnoreCase)
                    ? App.Services.Resolve<QQPlayer.Core.Jellyfin.JellyfinClient>().GetPlaybackHttpHeaderFields()
                    : null;

                for (var i = 0; i <= SubtitleAsrService.LiveLookaheadWindows; i++)
                    _ = _asr.EnsureLiveWindowAsync(media.Path, modelId, index + i, headers, ct);
                if (!_asr.IsLiveWindowReady(index))
                    await _asr.EnsureLiveWindowAsync(media.Path, modelId, index, headers, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested) break;

                RunOnUi(ApplyLiveAsrText);
                var status = _asr.Status;
                if (!string.Equals(status, lastShownStatus, StringComparison.Ordinal) &&
                    !string.IsNullOrWhiteSpace(status) &&
                    (status.Contains("失败", StringComparison.Ordinal) ||
                     status.Contains("超时", StringComparison.Ordinal)))
                {
                    lastShownStatus = status;
                    RunOnUi(() => _manager.Player.Instance.TryCommand("show-text", "🎤 " + status, "2500"));
                }
                await Task.Delay(280, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            RunOnUi(() => SubtitleAsrStatus = "识别失败：" + ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_asrCts, null) || _asrCts.IsCancellationRequested)
                RunOnUi(() => IsSubtitleAsrRunning = false);
            _library.SetBackgroundWorkPaused(_manager.CurrentMedia is not null || _flashEngine.IsActive);
        }
    }

    private void StopAsrSession()
    {
        try { _asrCts?.Cancel(); } catch { }
        _asrCts = null;
        _asrLiveForced = false;
    }

    private void CancelAsr()
    {
        StopAsrSession();
        RunOnUi(() =>
        {
            IsSubtitleAsrRunning = false;
            NotifyOverlayActive();
        });
    }

    private async Task GenerateSubtitlesCoreAsync(bool force)
    {
        if (IsFlashActive) return;
        var media = _currentPlayingMedia ?? _manager.CurrentMedia;
        if (media is null || string.IsNullOrWhiteSpace(media.Path)) return;
        if (!force && _manager.Player.HasTextSubtitles()) return;

        var modelId = string.IsNullOrWhiteSpace(SubtitleAsrModel)
            ? WhisperAsrCatalog.DefaultModelId
            : SubtitleAsrModel;
        if (!force && _asr.TryGetCachedSrt(media.Path, modelId, out var existing))
        {
            AttachGeneratedSubtitle(existing);
            return;
        }

        CancelAsr();
        var cts = new CancellationTokenSource();
        _asrCts = cts;
        var path = media.Path;
        IsSubtitleAsrRunning = true;
        SubtitleAsrStatus = "准备识别字幕…";
        _library.SetBackgroundWorkPaused(true);
        IReadOnlyList<string>? headers = path.StartsWith("http", StringComparison.OrdinalIgnoreCase)
            ? App.Services.Resolve<QQPlayer.Core.Jellyfin.JellyfinClient>().GetPlaybackHttpHeaderFields()
            : null;
        try
        {
            var srt = await _asr.TranscribeAsync(path, modelId, headers, msg =>
            {
                RunOnUi(() =>
                {
                    SubtitleAsrStatus = msg;
                    _manager.Player.Instance.TryCommand("show-text", "🎤 " + msg, "4000");
                });
            }, cts.Token).ConfigureAwait(false);

            if (cts.IsCancellationRequested) return;
            if (string.IsNullOrEmpty(srt) || !File.Exists(srt))
            {
                RunOnUi(() => SubtitleAsrStatus = _asr.Status);
                return;
            }

            RunOnUi(() =>
            {
                if (_currentPlayingMedia is null ||
                    !string.Equals(_currentPlayingMedia.Path, path, StringComparison.OrdinalIgnoreCase))
                    return;
                AttachGeneratedSubtitle(srt);
            });
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            RunOnUi(() => SubtitleAsrStatus = "识别失败：" + ex.Message);
        }
        finally
        {
            if (ReferenceEquals(_asrCts, cts))
            {
                _asrCts = null;
                RunOnUi(() => IsSubtitleAsrRunning = false);
            }
            _library.SetBackgroundWorkPaused(_manager.CurrentMedia is not null || _flashEngine.IsActive);
        }
    }

    private void AttachOrReloadLiveSrt(string srtPath)
    {
        if (string.IsNullOrWhiteSpace(srtPath) || !File.Exists(srtPath)) return;
        try
        {
            _manager.Player.ReplaceExternalSubtitle(srtPath);
            _attachedLiveSrt = srtPath;
            RefreshTracks();
            ApplyNativeSubtitleVisibility();
            ApplyLiveAsrText();
            NotifyOverlayActive();
        }
        catch (Exception ex)
        {
            App.Logger?.LogWarning(ex, "Failed to attach live ASR subtitle {Path}", srtPath);
        }
    }

    private void AttachGeneratedSubtitle(string srtPath)
    {
        _manager.AddSubtitleFile(srtPath);
        RefreshTracks();
        _lookahead.Reset();
        RestartPrefetchLoop();
        SubtitleAsrStatus = "已载入识别字幕";
        ApplyNativeSubtitleVisibility();
        NotifyOverlayActive();
    }

    public async Task LoadExternalSubtitleAsync()
    {
        if (!HasMedia || IsFlashActive) return;
        var picker = new FileOpenPicker
        {
            SuggestedStartLocation = PickerLocationId.VideosLibrary
        };
        picker.FileTypeFilter.Add(".srt");
        picker.FileTypeFilter.Add(".ass");
        picker.FileTypeFilter.Add(".ssa");
        picker.FileTypeFilter.Add(".vtt");
        picker.FileTypeFilter.Add(".sub");
        picker.FileTypeFilter.Add(".lrc");
        picker.FileTypeFilter.Add(".idx");
        if (MainWindow.Instance is { Hwnd: var hwnd } && hwnd != IntPtr.Zero)
            InitializeWithWindow.Initialize(picker, hwnd);
        var file = await picker.PickSingleFileAsync();
        if (file is not null)
        {
            _manager.AddSubtitleFile(file.Path);
            RefreshTracks();
        }
    }

    public MediaDetails? GetMediaDetails() => IsFlashActive ? null : _manager.GetMediaDetails();

    public void ToggleAlwaysOnTop()
    {
        if (MainWindow.Instance?.AppWindow.Presenter is Microsoft.UI.Windowing.OverlappedPresenter presenter)
        {
            presenter.IsAlwaysOnTop = !presenter.IsAlwaysOnTop;
            IsAlwaysOnTop = presenter.IsAlwaysOnTop;
            if (!IsFlashActive)
            {
                _manager.Player.Instance.TryCommand("show-text", IsAlwaysOnTop ? "📌 窗口置顶已开启" : "📌 窗口置顶已取消", "1500");
            }
        }
    }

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

    private bool ShouldDispatchPosition()
    {
        var now = Environment.TickCount64;
        var prev = Volatile.Read(ref _lastPositionDispatchMs);
        if (now - prev < 200) return false;
        return Interlocked.CompareExchange(ref _lastPositionDispatchMs, now, prev) == prev;
    }

    public void RefreshAdjacentForCurrent() => _ = RefreshAdjacentAsync(_currentPlayingMedia);

    private async Task BackfillMediaMetadataAsync(QQPlayer.Data.Entities.MediaFile media)
    {
        try
        {
            var details = await Task.Run(() => _manager.GetMediaDetails()).ConfigureAwait(false);
            var dur = details.Duration > 0 ? details.Duration : (double?)null;
            var w = details.Width > 0 ? details.Width : (int?)null;
            var h = details.Height > 0 ? details.Height : (int?)null;
            var vc = string.IsNullOrWhiteSpace(details.VideoCodec) || details.VideoCodec == "未知" ? null : details.VideoCodec;
            var ac = string.IsNullOrWhiteSpace(details.AudioCodec) || details.AudioCodec == "未知" ? null : details.AudioCodec;
            if (dur is null && w is null && h is null && vc is null && ac is null) return;

            if (media.Duration is null or <= 0 && dur is > 0) media.Duration = dur;
            if (media.Width is null or <= 0 && w is > 0) media.Width = w;
            if (media.Height is null or <= 0 && h is > 0) media.Height = h;
            if (string.IsNullOrWhiteSpace(media.VideoCodec) && vc is not null) media.VideoCodec = vc;
            if (string.IsNullOrWhiteSpace(media.AudioCodec) && ac is not null) media.AudioCodec = ac;

            await _library.UpdateMediaMetadataAsync(media.Id, dur, w, h, vc, ac).ConfigureAwait(false);
        }
        catch
        {
        }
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
        if (_queue.TryLocate(media))
        {
            var canPrev = _queue.HasRelative(-1);
            var canNext = _queue.HasRelative(1);
            _dispatcher.TryEnqueue(() =>
            {
                CanPlayPrevious = canPrev;
                CanPlayNext = canNext;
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
