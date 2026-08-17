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
    private IPlaybackProgressStore? _activeStore;
    private string? _activeKey;

    public MediaFile? CurrentMedia { get; private set; }
    public string? CurrentProgressKey => _activeKey;
    public MpvPlayer Player => _player;
    public EnhancementPipeline Pipeline => _pipeline;

    /// <summary>A media file started playing: (media, resumePositionOrNull).</summary>
    public event Action<MediaFile, double?>? MediaLoaded;
    /// <summary>Playback finished: (media, reason).</summary>
    public event Action<MediaFile, PlaybackEndedReason>? PlaybackEnded;
    public event Action<double>? PositionChanged;
    public event Action<double>? DurationChanged;
    public event Action<bool>? PauseChanged;
    public event Action<string>? ErrorOccurred;
    public event Action? FileReady;

    public PlaybackManager(MpvPlayer player, EnhancementPipeline pipeline,
        IPlaybackProgressStore history, ILogger? logger = null)
    {
        _player = player;
        _pipeline = pipeline;
        _localHistory = history;
        _logger = logger;

        _player.PositionChanged += p => PositionChanged?.Invoke(p);
        _player.DurationChanged += d => DurationChanged?.Invoke(d);
        _player.PauseChanged += p =>
        {
            PauseChanged?.Invoke(p);
            _ = FlushProgressAsync();
        };
        _player.PlaybackEnded += OnPlayerEnded;
        _player.LoadFailed += msg => ErrorOccurred?.Invoke(msg);
        _player.FileReady += () => FileReady?.Invoke();
    }

    /// <summary>Resume point for a file, or null when it should start from the beginning.</summary>
    public Task<double?> GetResumePointAsync(MediaFile media, CancellationToken ct = default) =>
        media.Id > 0 ? _localHistory.GetResumePointAsync(media.Id.ToString(), ct) : Task.FromResult<double?>(null);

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
        await FlushProgressAsync(ct);

        CurrentMedia = media;
        _activeStore = store ?? (media.Id > 0 ? _localHistory : null);
        _activeKey = progressKey ?? (media.Id > 0 ? media.Id.ToString() : null);
        if (_activeStore is not null && _activeKey is not null)
        {
            try { await _activeStore.OnPlaybackStartedAsync(_activeKey, startPosition, ct); }
            catch (Exception ex) { _logger?.LogWarning(ex, "Progress start report failed"); }
        }

        await Task.Run(() =>
        {
            _pipeline.ApplyDecodeMode();
            _player.Load(media.Path, startPosition);
            _pipeline.ApplyAll();
        }, ct);

        StartSaveTimer();
        MediaLoaded?.Invoke(media, startPosition);
    }

    /// <summary>Restarts the current file from the beginning.</summary>
    public void TogglePause() => _player.TogglePause();
    public void Pause() => _player.Pause();
    public void Play() => _player.Play();

    /// <summary>Stops playback and persists the position reached before stopping.</summary>
    public void Stop()
    {
        var pos = _player.Position;
        var dur = _player.Duration;
        var media = CurrentMedia;
        var store = _activeStore;
        var key = _activeKey;

        StopSaveTimer();
        _player.Stop();
        CurrentMedia = null;
        _activeStore = null;
        _activeKey = null;

        if (media is not null && store is not null && !string.IsNullOrEmpty(key) && pos is { } p && p >= 0)
        {
            _ = store.OnPlaybackStoppedAsync(key, p, dur ?? 0, completed: false);
        }
        if (media is not null) PlaybackEnded?.Invoke(media, PlaybackEndedReason.Stopped);
    }

    public void Seek(double seconds) => _player.Seek(seconds);
    public void SeekRelative(double seconds) => _player.SeekRelative(seconds);
    public void SetVolume(double volume) => _player.SetVolume(volume);
    public double? GetVolume() => _player.GetVolume();
    public void SetMute(bool mute) => _player.SetMute(mute);
    public void SetSpeed(double speed) => _player.SetSpeed(speed);
    public void Screenshot(string filePath) => _player.Screenshot(filePath);
    public void SetSubtitleMargin(int marginY) => _player.SetSubtitleMargin(marginY);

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

    private async Task PersistProgressAsync(CancellationToken ct = default)
    {
        if (_activeStore is null || string.IsNullOrEmpty(_activeKey)) return;
        var position = _player.Position;
        var duration = _player.Duration;
        if (position is not { } pos || pos < 0) return;
        try
        {
            var paused = _player.IsPaused ?? false;
            await _activeStore.SaveProgressAsync(_activeKey, pos, duration ?? 0, paused, ct);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Progress save failed for {Key}", _activeKey);
        }
    }

    private async void OnPlayerEnded(PlaybackEndedReason reason)
    {
        var media = CurrentMedia;
        var store = _activeStore;
        var key = _activeKey;
        if (media is null) return;
        try
        {
            var pos = _player.Position ?? 0;
            var dur = _player.Duration ?? 0;
            if (store is not null && !string.IsNullOrEmpty(key))
            {
                var completed = reason == PlaybackEndedReason.Completed ||
                               (dur > 0 && dur - pos <= ResumePolicy.EndToleranceSeconds);
                await store.OnPlaybackStoppedAsync(key, pos, dur, completed);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "History write on end failed for {File}", media.Path);
        }
        finally
        {
            StopSaveTimer();
            CurrentMedia = null;
            _activeStore = null;
            _activeKey = null;
            PlaybackEnded?.Invoke(media, reason);
        }
    }

    public async Task FlushProgressAsync(CancellationToken ct = default)
    {
        await PersistProgressAsync(ct);
    }

    public void Dispose()
    {
        StopSaveTimer();
        var media = CurrentMedia;
        var store = _activeStore;
        var key = _activeKey;
        double pos = 0;
        double dur = 0;
        try
        {
            pos = _player.Position ?? 0;
            dur = _player.Duration ?? 0;
        }
        catch
        {
        }
        try { _player.Dispose(); } catch { }
        if (media is not null && store is not null && !string.IsNullOrEmpty(key) && pos >= 0)
        {
            try { store.OnPlaybackStoppedAsync(key, pos, dur, completed: false).ConfigureAwait(false).GetAwaiter().GetResult(); }
            catch { }
        }
        CurrentMedia = null;
        _activeStore = null;
        _activeKey = null;
    }
}
