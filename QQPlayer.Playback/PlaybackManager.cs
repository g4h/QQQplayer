using Microsoft.Extensions.Logging;
using QQPlayer.Core.Policies;
using QQPlayer.Core.Services;
using QQPlayer.Data.Entities;

namespace QQPlayer.Playback;

/// <summary>
/// Playback orchestration: media lifecycle, resume handling, periodic progress
/// persistence (≈5s) and completion marking. Business rules live in Core policies.
/// </summary>
public sealed class PlaybackManager : IDisposable
{
    private readonly MpvPlayer _player;
    private readonly EnhancementPipeline _pipeline;
    private readonly IPlaybackProgressStore _localHistory;
    private readonly ILogger? _logger;
    private System.Threading.Timer? _saveTimer;
    private readonly object _gate = new();
    private readonly SemaphoreSlim _playbackGate = new(1, 1);
    private readonly SemaphoreSlim _progressGate = new(1, 1);
    private readonly object _sessionGate = new();
    private Task _pendingProgressWrite = Task.CompletedTask;
    private bool _disposed;
    private IPlaybackProgressStore? _activeStore;
    private string? _activeKey;
    private long _playbackSessionId;
    private long _pendingReadySessionId = -1;
    private long _notifiedReadySessionId = -1;
    private CancellationTokenSource? _loadCts;
    public MediaFile? CurrentMedia { get; private set; }
    public string? CurrentProgressKey => _activeKey;
    public IPlaybackProgressStore? ActiveStore => _activeStore;
    public MpvPlayer Player => _player;
    public EnhancementPipeline Pipeline => _pipeline;
    public long CurrentSessionId => Interlocked.Read(ref _playbackSessionId);

    /// <summary>A media file started playing: (media, resumePositionOrNull).</summary>
    public event Action<MediaFile, double?>? MediaLoaded;
    /// <summary>Playback finished: (media, reason).</summary>
    public event Action<MediaFile, PlaybackEndedReason>? PlaybackEnded;
    public event Action<double>? PositionChanged;
    public event Action<double>? DurationChanged;
    public event Action<bool>? PauseChanged;
    public event Action<string>? ErrorOccurred;
    public event Action? FileReady;
    public event Action<string>? SubtitleTextChanged;
    /// <summary>Fired when current media is set or cleared so background work can pause.</summary>
    public event Action? PlaybackActivityChanged;

    private double _lastKnownPosition;
    private double _lastKnownDuration;

    public PlaybackManager(MpvPlayer player, EnhancementPipeline pipeline,
        IPlaybackProgressStore history, ILogger? logger = null)
    {
        _player = player;
        _pipeline = pipeline;
        _localHistory = history;
        _logger = logger;

        _player.PositionChanged += p =>
        {
            _lastKnownPosition = p;
            PositionChanged?.Invoke(p);
        };
        _player.DurationChanged += d =>
        {
            _lastKnownDuration = d;
            DurationChanged?.Invoke(d);
        };
        _player.SubtitleTextChanged += text => SubtitleTextChanged?.Invoke(text);
        _player.PauseChanged += p =>
        {
            PauseChanged?.Invoke(p);
            _ = FlushProgressAsync();
        };
        _player.PlaybackEnded += OnPlayerEnded;
        _player.LoadFailed += msg => ErrorOccurred?.Invoke(msg);
        _player.FileReady += OnPlayerFileReady;
        _player.StatsInterpolationInfoProvider = () =>
        {
            var src = _player.GetSourceFps();
            var disp = _player.GetDisplayFps();
            var vf = _player.GetVideoFilterChain();
            return _pipeline.GetInterpolationStats(src, disp, vf);
        };
    }

    private void OnPlayerFileReady()
    {
        var session = Interlocked.Read(ref _playbackSessionId);
        if (session != _pendingReadySessionId || session == _notifiedReadySessionId || CurrentMedia is null) return;
        _notifiedReadySessionId = session;
        _ = ApplyEnhancementsAfterLoadAsync(session);
        StartSaveTimer();
        FileReady?.Invoke();
        MediaLoaded?.Invoke(CurrentMedia, _player.Position ?? 0);
    }

    private async Task ApplyEnhancementsAfterLoadAsync(long session)
    {
        await Task.Yield();
        if (session != CurrentSessionId || CurrentMedia is null) return;
        try
        {
            _pipeline.ApplyAll();
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to apply playback enhancements after file load");
        }
    }

    /// <summary>Resume point for a file, or null when it should start from the beginning.</summary>
    public Task<double?> GetResumePointAsync(MediaFile media, CancellationToken ct = default)
    {
        if (media.Id > 0) return _localHistory.GetResumePointAsync(media.Id.ToString(), ct);
        if (!string.IsNullOrEmpty(media.ExternalId) && _activeStore is not null)
            return _activeStore.GetResumePointAsync(media.ExternalId, ct);
        return Task.FromResult<double?>(null);
    }

    public Task<double?> GetResumePointAsync(IPlaybackProgressStore store, string key, CancellationToken ct = default) =>
        store.GetResumePointAsync(key, ct);

    /// <summary>
    /// Starts playback from <paramref name="startPosition"/> seconds (0 = beginning).
    /// The UI queries <see cref="GetResumePointAsync"/> first and asks the user whether
    /// to continue; the decision lands here as the start position.
    /// </summary>
    public Task StartPlaybackAsync(MediaFile media, double startPosition = 0,
        CancellationToken ct = default) =>
        StartPlaybackAsync(media, startPosition, store: null, progressKey: null, ct);

    /// <param name="store">Progress sink for this item. Null uses local SQLite when <see cref="MediaFile.Id"/> is set.</param>
    /// <param name="progressKey">Store key (Jellyfin item id, or local media id).</param>
    public async Task StartPlaybackAsync(MediaFile media, double startPosition,
        IPlaybackProgressStore? store, string? progressKey, CancellationToken ct = default)
    {
        CancellationTokenSource linkedCts;
        long sessionId;
        lock (_sessionGate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            _loadCts?.Cancel();
            _loadCts?.Dispose();
            linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            _loadCts = linkedCts;
            sessionId = Interlocked.Increment(ref _playbackSessionId);
        }

        var token = linkedCts.Token;
        await _playbackGate.WaitAsync(token);
        try
        {
            token.ThrowIfCancellationRequested();
            StopSaveTimer();
            await PersistProgressAsync(CancellationToken.None);
            await DrainProgressWritesAsync(token);
            CurrentMedia = media;
            _activeStore = store ?? (media.Id > 0 ? _localHistory : null);
            _activeKey = progressKey ?? (media.Id > 0 ? media.Id.ToString() : null);
            _lastKnownPosition = startPosition;
            _lastKnownDuration = media.Duration ?? 0;

            if (_activeStore is not null && _activeKey is not null)
            {
                try { await _activeStore.OnPlaybackStartedAsync(_activeKey, startPosition, token); }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch (Exception ex) { _logger?.LogWarning(ex, "Progress start report failed"); }
            }

            token.ThrowIfCancellationRequested();
            _pendingReadySessionId = sessionId;
            _notifiedReadySessionId = -1;
            _pipeline.ApplyDecodeMode();
            PlaybackActivityChanged?.Invoke();
            _player.Load(media.Path, startPosition);
            _player.Play();
            token.ThrowIfCancellationRequested();
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            _logger?.LogDebug("StartPlaybackAsync cancelled for {File}", media.Path);
            throw;
        }
        catch
        {
            if (Interlocked.Read(ref _playbackSessionId) == sessionId)
            {
                CurrentMedia = null;
                _activeStore = null;
                _activeKey = null;
            }
            throw;
        }
        finally
        {
            _playbackGate.Release();
        }
    }

    /// <summary>Restarts the current file from the beginning.</summary>
    public void TogglePause() => _player.TogglePause();
    public void Pause() => _player.Pause();
    public void Play() => _player.Play();

    /// <summary>Stops playback asynchronously and persists the position reached before stopping.</summary>
    public async Task StopAsync(CancellationToken ct = default)
    {
        CancellationTokenSource? load;
        lock (_sessionGate)
        {
            Interlocked.Increment(ref _playbackSessionId);
            load = _loadCts;
            _loadCts = null;
        }
        load?.Cancel();
        load?.Dispose();

        await _playbackGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var pos = (_player.Position is { } p && double.IsFinite(p) && p >= 0) ? p : _lastKnownPosition;
            var dur = (_player.Duration is { } val && double.IsFinite(val) && val > 0) ? val : _lastKnownDuration;
            var media = CurrentMedia;
            var store = _activeStore;
            var key = _activeKey;

            StopSaveTimer();
            _pipeline.NotifyPlaybackStopped();
            _player.Stop();
            CurrentMedia = null;
            _activeStore = null;
            _activeKey = null;
            PlaybackActivityChanged?.Invoke();

            if (media is not null && store is not null && !string.IsNullOrEmpty(key) &&
                double.IsFinite(pos) && pos >= 0)
            {
                var d = (double.IsFinite(dur) && dur > 0) ? dur : 0;
                var completed = d > 0 && d - pos <= ResumePolicy.EndToleranceSeconds;
                await QueueProgressWrite(() => store.OnPlaybackStoppedAsync(key, pos, d, completed: completed),
                    "Failed to save stop progress");
                PlaybackEnded?.Invoke(media, completed ? PlaybackEndedReason.Completed : PlaybackEndedReason.Stopped);
            }
            else if (media is not null)
            {
                PlaybackEnded?.Invoke(media, PlaybackEndedReason.Stopped);
            }
        }
        finally
        {
            _playbackGate.Release();
        }
    }

    public void Seek(double seconds) => _player.Seek(seconds);
    public void SeekRelative(double seconds) => _player.SeekRelative(seconds);
    public void SetVolume(double volume) => _player.SetVolume(volume);
    public void ShowVolumeOsd(double volume) => _player.ShowVolumeOsd(volume);
    public double? GetVolume() => _player.GetVolume();
    public void SetMute(bool mute) => _player.SetMute(mute);
    public void SetSpeed(double speed) => _player.SetSpeed(speed);
    public void Screenshot(string filePath) => _player.Screenshot(filePath);
    public string? TakeScreenshot(string? targetDir = null) => _player.TakeScreenshot(targetDir);
    public void SetSubtitleMargin(int marginY) => _player.SetSubtitleMargin(marginY);
    public void SetAspectRatio(string ratio) => _player.SetAspectRatio(ratio);
    public string GetAspectRatio() => _player.GetAspectRatio();
    public void SetRotation(int degrees) => _player.SetRotation(degrees);
    public int GetRotation() => _player.GetRotation();
    public void SetHorizontalFlip(bool flip) => _player.SetHorizontalFlip(flip);
    public bool GetHorizontalFlip() => _player.GetHorizontalFlip();
    public void SetVerticalFlip(bool flip) => _player.SetVerticalFlip(flip);
    public bool GetVerticalFlip() => _player.GetVerticalFlip();
    public double AdjustAudioDelay(double delta) => _player.AdjustAudioDelay(delta);
    public double AdjustSubtitleDelay(double delta) => _player.AdjustSubtitleDelay(delta);
    public void StepFrame(bool forward) => _player.StepFrame(forward);
    public void AddSubtitleFile(string path) => _player.AddSubtitleFile(path);
    public MediaDetails GetMediaDetails() => _player.GetMediaDetails();

    private void StartSaveTimer()
    {
        StopSaveTimer();
        lock (_gate)
        {
            _saveTimer = new System.Threading.Timer(_ => _ = PersistProgressAsync(), null, TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(5));
        }
    }

    private void StopSaveTimer()
    {
        lock (_gate)
        {
            _saveTimer?.Dispose();
            _saveTimer = null;
        }
    }

    private Task PersistProgressAsync(CancellationToken ct = default)
    {
        var store = _activeStore;
        var key = _activeKey;
        if (store is null || string.IsNullOrEmpty(key)) return Task.CompletedTask;

        var position = _player.Position;
        var duration = _player.Duration;
        if (position is not { } pos || !double.IsFinite(pos) || pos < 0) return Task.CompletedTask;

        var dur = (duration is { } d && double.IsFinite(d) && d > 0) ? d : 0;
        if (dur > 0 && pos > dur) pos = dur;
        var paused = _player.IsPaused ?? false;
        return QueueProgressWrite(() => store.SaveProgressAsync(key, pos, dur, paused, ct),
            "Progress save failed for " + key, cancellationToken: ct);
    }

    private void OnPlayerEnded(PlaybackEndedReason reason)
    {
        var session = Interlocked.Read(ref _playbackSessionId);
        try
        {
            if (!_playbackGate.Wait(TimeSpan.FromSeconds(2)))
                return;
        }
        catch (ObjectDisposedException) { return; }

        MediaFile? media = null;
        IPlaybackProgressStore? store = null;
        string? key = null;
        double pos = 0;
        double dur = 0;
        try
        {
            if (_disposed || session != Interlocked.Read(ref _playbackSessionId))
                return;
            media = CurrentMedia;
            store = _activeStore;
            key = _activeKey;
            if (media is null) return;

            pos = (_player.Position is { } p && double.IsFinite(p) && p >= 0) ? p : _lastKnownPosition;
            dur = (_player.Duration is { } val && double.IsFinite(val) && val > 0) ? val : _lastKnownDuration;

            StopSaveTimer();
            CurrentMedia = null;
            _activeStore = null;
            _activeKey = null;
            PlaybackActivityChanged?.Invoke();
        }
        finally
        {
            try { _playbackGate.Release(); } catch { }
        }

        if (media is null) return;
        var ended = media;
        var completed = reason == PlaybackEndedReason.Completed ||
                       (dur > 0 && dur - pos <= ResumePolicy.EndToleranceSeconds);
        var effectiveReason = completed ? PlaybackEndedReason.Completed : reason;
        QueueProgressWrite(async () =>
        {
            if (store is not null && !string.IsNullOrEmpty(key))
            {
                await store.OnPlaybackStoppedAsync(key, pos, dur, completed);
            }
        }, "History write on end failed for " + ended.Path, () => PlaybackEnded?.Invoke(ended, effectiveReason));
    }

    public void SetSubtitleVisibility(bool visible) => _player.SetSubtitleVisibility(visible);

    public async Task FlushProgressAsync(CancellationToken ct = default)
    {
        await PersistProgressAsync(ct);
    }

    private Task QueueProgressWrite(Func<Task> write, string errorMessage, Action? completed = null,
        CancellationToken cancellationToken = default)
    {
        lock (_gate)
        {
            _pendingProgressWrite = RunProgressWriteAsync(
                _pendingProgressWrite, write, errorMessage, completed, cancellationToken);
            return _pendingProgressWrite;
        }
    }

    private async Task RunProgressWriteAsync(Task previous, Func<Task> write, string errorMessage,
        Action? completed, CancellationToken cancellationToken)
    {
        try
        {
            await previous.ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            await _progressGate.WaitAsync(cancellationToken).ConfigureAwait(false);
            try { await write().ConfigureAwait(false); }
            finally { _progressGate.Release(); }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "{Message}", errorMessage);
        }
        finally
        {
            completed?.Invoke();
        }
    }

    private Task DrainProgressWritesAsync(CancellationToken ct)
    {
        Task pending;
        lock (_gate) pending = _pendingProgressWrite;
        return pending.WaitAsync(ct);
    }

    /// <summary>Toggles on-screen display of real-time playback statistics (Shift + I / i).</summary>
    public void ToggleStats() => _player.ToggleStats();

    public void Dispose()
    {
        CancellationTokenSource? load;
        lock (_sessionGate)
        {
            if (_disposed) return;
            _disposed = true;
            Interlocked.Increment(ref _playbackSessionId);
            load = _loadCts;
            _loadCts = null;
        }
        load?.Cancel();
        load?.Dispose();

        StopSaveTimer();
        var entered = false;
        try { entered = _playbackGate.Wait(TimeSpan.FromSeconds(2)); }
        catch (ObjectDisposedException) { return; }
        if (!entered)
        {
            _logger?.LogWarning("Playback gate timed out during dispose; retrying after cancel");
            try { entered = _playbackGate.Wait(TimeSpan.FromSeconds(2)); }
            catch (ObjectDisposedException) { return; }
        }
        if (!entered)
            _logger?.LogWarning("Playback still busy; destroying player anyway");
        try
        {
            var media = CurrentMedia;
            var store = _activeStore;
            var key = _activeKey;
            var pos = (_player.Position is { } p && double.IsFinite(p) && p >= 0) ? p : _lastKnownPosition;
            var dur = (_player.Duration is { } val && double.IsFinite(val) && val > 0) ? val : _lastKnownDuration;
            if (media is not null && store is not null && !string.IsNullOrEmpty(key) &&
                double.IsFinite(pos) && pos >= 0)
            {
                var d = double.IsFinite(dur) && dur > 0 ? dur : 0;
                var completed = d > 0 && d - pos <= ResumePolicy.EndToleranceSeconds;
                QueueProgressWrite(() => store.OnPlaybackStoppedAsync(key, pos, d, completed: completed),
                    "Failed to save shutdown progress");
                PlaybackEnded?.Invoke(media, completed ? PlaybackEndedReason.Completed : PlaybackEndedReason.Stopped);
            }
            else if (media is not null)
            {
                PlaybackEnded?.Invoke(media, PlaybackEndedReason.Stopped);
            }
            try
            {
                using var drainCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(2000));
                DrainProgressWritesAsync(drainCts.Token).GetAwaiter().GetResult();
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Timed out flushing playback progress on shutdown");
            }
            _pipeline.Dispose();
            _player.Dispose();
            CurrentMedia = null;
            _activeStore = null;
            _activeKey = null;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Playback shutdown failed");
        }
        finally
        {
            if (entered)
            {
                try { _playbackGate.Release(); } catch { }
            }
            try { _playbackGate.Dispose(); } catch { }
            try { _progressGate.Dispose(); } catch { }
        }
    }
}
