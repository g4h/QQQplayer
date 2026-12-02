namespace QQPlayer.Core.Services;

/// <summary>Playback progress for one identity key (local media id or Jellyfin item id).</summary>
public interface IPlaybackProgressStore
{
    Task<double?> GetResumePointAsync(string key, CancellationToken ct = default);

    Task OnPlaybackStartedAsync(string key, double startPosition, CancellationToken ct = default);

    Task SaveProgressAsync(string key, double position, double duration, bool paused, CancellationToken ct = default);

    Task OnPlaybackStoppedAsync(string key, double position, double duration, bool completed, CancellationToken ct = default);
}
