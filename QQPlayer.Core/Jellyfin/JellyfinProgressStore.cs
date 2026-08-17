using QQPlayer.Core.Policies;
using QQPlayer.Core.Services;

namespace QQPlayer.Core.Jellyfin;

/// <summary>Progress follows the Jellyfin user account (Sessions + UserData). Never writes local SQLite.</summary>
public sealed class JellyfinProgressStore : IPlaybackProgressStore
{
    private readonly JellyfinClient _client;

    public JellyfinProgressStore(JellyfinClient client)
    {
        _client = client;
    }

    public async Task<double?> GetResumePointAsync(string key, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(key) || !_client.IsConnected) return null;
        var item = await _client.GetItemAsync(key, ct).ConfigureAwait(false);
        var data = item?.UserData;
        if (data is null) return null;
        var duration = item!.DurationSeconds ?? 0;
        var position = data.PlaybackPositionTicks / 10_000_000.0;
        return ResumePolicy.GetResumePoint(position, duration, data.Played);
    }

    public Task OnPlaybackStartedAsync(string key, double startPosition, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(key) || !_client.IsConnected) return Task.CompletedTask;
        var session = _client.NewPlaySession();
        return _client.PostSessionAsync("/Sessions/Playing", new
        {
            ItemId = key,
            PlaySessionId = session,
            CanSeek = true,
            IsPaused = false,
            IsMuted = false,
            PlayMethod = "DirectPlay",
            PositionTicks = ToTicks(startPosition),
            EventName = "TimeUpdate"
        }, ct);
    }

    public Task SaveProgressAsync(string key, double position, double duration, bool paused, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(key) || !_client.IsConnected) return Task.CompletedTask;
        return _client.PostSessionAsync("/Sessions/Playing/Progress", new
        {
            ItemId = key,
            PlaySessionId = _client.PlaySessionId,
            CanSeek = true,
            IsPaused = paused,
            IsMuted = false,
            PlayMethod = "DirectPlay",
            PositionTicks = ToTicks(position),
            EventName = paused ? "Pause" : "TimeUpdate"
        }, ct);
    }

    public Task OnPlaybackStoppedAsync(string key, double position, double duration, bool completed, CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(key) || !_client.IsConnected) return Task.CompletedTask;
        var ticks = completed && duration > 0 ? ToTicks(duration) : ToTicks(position);
        var stop = _client.PostSessionAsync("/Sessions/Playing/Stopped", new
        {
            ItemId = key,
            PlaySessionId = _client.PlaySessionId,
            PositionTicks = ticks,
            Failed = false
        }, ct);
        if (!completed) return stop;
        return FinishPlayedAsync(key, stop, ct);
    }

    private async Task FinishPlayedAsync(string key, Task stop, CancellationToken ct)
    {
        await stop.ConfigureAwait(false);
        await _client.MarkPlayedAsync(key, ct).ConfigureAwait(false);
    }

    private static long ToTicks(double seconds) =>
        (long)(Math.Max(0, seconds) * 10_000_000.0);
}
