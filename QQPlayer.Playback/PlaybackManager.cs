using Microsoft.Extensions.Logging;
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
    private readonly PlaybackHistoryService _history;
    private readonly ILogger? _logger;
    private System.Threading.Timer? _saveTimer;
    private readonly object _gate = new();

    public MediaFile? CurrentMedia { get; private set; }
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
        PlaybackHistoryService history, ILogger? logger = null)
    {
        _player = player;
        _pipeline = pipeline;
        _history = history;
        _logger = logger;

        _player.PositionChanged += p => PositionChanged?.Invoke(p);
        _player.DurationChanged += d => DurationChanged?.Invoke(d);
        _player.PauseChanged += p => PauseChanged?.Invoke(p);
        _player.PlaybackEnded += OnPlayerEnded;
        _player.LoadFailed += msg => ErrorOccurred?.Invoke(msg);
        _player.FileReady += () => FileReady?.Invoke();
    }

    /// <summary>Resume point for a file, or null when it should start from the beginning.</summary>
    public Task<double?> GetResumePointAsync(MediaFile media, CancellationToken ct = default) =>
        _history.GetResumePointAsync(media.Id, ct);

    /// <summary>
    /// Starts playback from <paramref name="startPosition"/> seconds (0 = beginning).
    /// The UI queries <see cref="GetResumePointAsync"/> first and asks the user whether
    /// to continue; the decision lands here as the start position.
    /// </summary>
    public async Task StartPlaybackAsync(MediaFile media, double startPosition = 0,
        CancellationToken ct = default)
    {
        await FlushProgressAsync(ct);

        CurrentMedia = media;
        // mpv property reads/commands run on a worker thread so they never block the UI.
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
        StopSaveTimer();
        _player.Stop();
        CurrentMedia = null;
        if (media is not null && pos is { } p && p > 0 && media.Id != 0)
        {
            _ = _history.SaveProgressAsync(media.Id, p, dur ?? 0);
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
        if (CurrentMedia is not { } media || media.Id == 0) return;
        var position = _player.Position;
        var duration = _player.Duration;
        if (position is not { } pos || pos < 0) return;
        try
        {
            await _history.SaveProgressAsync(media.Id, pos, duration ?? 0, ct);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Progress save failed for {File}", media.Path);
        }
    }

    private async void OnPlayerEnded(PlaybackEndedReason reason)
    {
        var media = CurrentMedia;
        if (media is null) return;
        try
        {
            if (reason == PlaybackEndedReason.Completed)
            {
                await _history.MarkCompletedAsync(media.Id, _player.Duration ?? 0);
            }
            else
            {
                await FlushProgressAsync();
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "History write on end failed for {File}", media.Path);
        }
        StopSaveTimer();
        PlaybackEnded?.Invoke(media, reason);
    }

    public async Task FlushProgressAsync(CancellationToken ct = default)
    {
        await PersistProgressAsync(ct);
    }

    public void Dispose()
    {
        StopSaveTimer();
        var media = CurrentMedia;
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
        CurrentMedia = null;
        try { _player.Dispose(); } catch { }
        if (media is { Id: > 0 } && pos > 0)
        {
            try
            {
                _history.SaveProgressAsync(media.Id, pos, dur).ConfigureAwait(false).GetAwaiter().GetResult();
            }
            catch
            {
            }
        }
    }
}
