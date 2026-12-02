using System.Text.Json;
using QQPlayer.Core.Policies;
using QQPlayer.Core.Services;

namespace QQPlayer.Core.Jellyfin;

/// <summary>
/// Progress follows the Jellyfin user account (Sessions + UserData). Never writes local SQLite.
/// A small on-disk queue keeps the latest unsent position per item so progress survives brief
/// network outages and is replayed once the server is reachable again.
/// </summary>
public sealed class JellyfinProgressStore : IPlaybackProgressStore, IDisposable
{
    private readonly JellyfinClient _client;
    private readonly object _gate = new();
    private SessionQueue? _session;
    private readonly Dictionary<string, PendingEntry> _pending = new(StringComparer.Ordinal);
    private readonly string _pendingFile;

    public JellyfinProgressStore(JellyfinClient client, string? pendingFile = null)
    {
        _client = client;
        _pendingFile = pendingFile ?? Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Qplayer", "jellyfin-pending.json");
        Directory.CreateDirectory(Path.GetDirectoryName(_pendingFile)!);
        LoadPending();
        _client.ConnectionChanged += OnConnectionChanged;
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

        var sessionId = _client.NewPlaySession();
        var next = new SessionQueue(sessionId, key);
        SessionQueue? previous;
        lock (_gate)
        {
            previous = _session;
            _session = next;
        }
        previous?.Cancel();

        return Enqueue(next, "/Sessions/Playing", new
        {
            ItemId = key,
            PlaySessionId = sessionId,
            CanSeek = true,
            IsPaused = false,
            IsMuted = false,
            PlayMethod = _client.LastPlayMethod,
            PositionTicks = ToTicks(startPosition),
            EventName = "TimeUpdate"
        });
    }

    public Task SaveProgressAsync(string key, double position, double duration, bool paused, CancellationToken ct = default)
    {
        var session = CurrentSession(key);
        if (session is null || !_client.IsConnected) return Task.CompletedTask;

        var body = new
        {
            ItemId = key,
            PlaySessionId = session.Id,
            CanSeek = true,
            IsPaused = paused,
            IsMuted = false,
            PlayMethod = _client.LastPlayMethod,
            PositionTicks = ToTicks(position),
            EventName = paused ? "Pause" : "TimeUpdate"
        };
        SetPending(key, position, duration, paused);
        return Enqueue(session, "/Sessions/Playing/Progress", body);
    }

    public Task OnPlaybackStoppedAsync(string key, double position, double duration, bool completed, CancellationToken ct = default)
    {
        if (completed)
        {
            ClearPending(key);
        }

        var session = CurrentSession(key);
        if (session is null || !_client.IsConnected)
        {
            if (completed && _client.IsConnected)
            {
                return _client.MarkPlayedAsync(key, ct);
            }
            return Task.CompletedTask;
        }

        var ticks = completed && duration > 0 ? ToTicks(duration) : ToTicks(position);
        Task stop;
        lock (session.Gate)
        {
            if (session.Closed || session.Cancellation.IsCancellationRequested)
            {
                if (completed)
                {
                    return _client.MarkPlayedAsync(key, ct);
                }
                return Task.CompletedTask;
            }
            session.Closed = true;
            var body = new
            {
                ItemId = key,
                PlaySessionId = session.Id,
                PositionTicks = ticks,
                Failed = false
            };
            session.Tail = RunAfterAsync(session.Tail, session, key, "/Sessions/Playing/Stopped", body, isStop: true);
            stop = session.Tail;
        }
        return FinishStopAsync(session, key, completed, stop, ct);
    }

    private async Task FinishStopAsync(SessionQueue session, string key, bool completed, Task stop, CancellationToken ct)
    {
        await stop.ConfigureAwait(false);
        try { await _client.StopTranscodingAsync(session.Id, ct).ConfigureAwait(false); }
        catch { }

        if (completed)
        {
            await _client.MarkPlayedAsync(key, ct).ConfigureAwait(false);
            ClearPending(key);
        }

        lock (_gate)
        {
            if (ReferenceEquals(_session, session)) _session = null;
        }
    }


    private SessionQueue? CurrentSession(string key)
    {
        lock (_gate)
            return _session is { } session && string.Equals(session.Key, key, StringComparison.Ordinal)
                ? session
                : null;
    }

    private Task Enqueue(SessionQueue session, string path, object body)
    {
        lock (session.Gate)
        {
            if (session.Cancellation.IsCancellationRequested) return Task.CompletedTask;
            session.Tail = RunAfterAsync(session.Tail, session, session.Key, path, body, isStop: false);
            return session.Tail;
        }
    }

    private async Task RunAfterAsync(Task predecessor, SessionQueue session, string key, string path, object body, bool isStop)
    {
        try
        {
            await predecessor.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception)
        {
            // A failed report must not break ordering for the remaining session reports.
        }

        if (session.Cancellation.IsCancellationRequested) return;

        using var linked = CancellationTokenSource.CreateLinkedTokenSource(session.Cancellation.Token);
        var succeeded = false;
        try
        {
            succeeded = await _client.PostSessionAsync(path, body, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (linked.IsCancellationRequested)
        {
        }
        catch
        {
        }

        if (succeeded)
        {
            ClearPending(key);
        }
    }

    // ---------- Pending offline queue ----------

    private void OnConnectionChanged(object? sender, EventArgs e)
    {
        if (!_client.IsConnected) return;
        _ = FlushPendingAsync();
    }

    private void SetPending(string key, double position, double duration, bool paused)
    {
        lock (_gate)
        {
            _pending[key] = new PendingEntry { Position = position, Duration = duration, Paused = paused, Timestamp = DateTime.UtcNow };
        }
        SavePending();
    }

    private void ClearPending(string key)
    {
        lock (_gate)
        {
            _pending.Remove(key);
        }
        SavePending();
    }

    private void SavePending()
    {
        try
        {
            Dictionary<string, PendingEntry> snapshot;
            lock (_gate) snapshot = new Dictionary<string, PendingEntry>(_pending);
            var json = JsonSerializer.Serialize(snapshot);
            var tmp = _pendingFile + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(tmp, json);
            File.Move(tmp, _pendingFile, overwrite: true);
        }
        catch
        {
            // Progress persistence is best-effort; never break playback for it.
        }
    }

    private void LoadPending()
    {
        try
        {
            if (!File.Exists(_pendingFile)) return;
            var json = File.ReadAllText(_pendingFile);
            var entries = JsonSerializer.Deserialize<Dictionary<string, PendingEntry>>(json);
            if (entries is null) return;
            lock (_gate)
            {
                _pending.Clear();
                foreach (var (k, v) in entries) _pending[k] = v;
            }
        }
        catch
        {
        }
    }

    private async Task FlushPendingAsync()
    {
        Dictionary<string, PendingEntry> snapshot;
        lock (_gate) snapshot = new Dictionary<string, PendingEntry>(_pending);
        var now = DateTime.UtcNow;
        foreach (var (key, entry) in snapshot)
        {
            if (entry.Position <= 0 || (now - entry.Timestamp) > TimeSpan.FromHours(2))
            {
                ClearPending(key);
                continue;
            }
            try
            {
                await _client.PostSessionAsync("/Sessions/Playing/Progress", new
                {
                    ItemId = key,
                    PlaySessionId = _client.PlaySessionId,
                    CanSeek = true,
                    IsPaused = entry.Paused,
                    IsMuted = false,
                    PlayMethod = "DirectPlay",
                    PositionTicks = ToTicks(entry.Position),
                    EventName = "TimeUpdate"
                }, CancellationToken.None).ConfigureAwait(false);
                ClearPending(key);
            }
            catch
            {
                // Leave pending for the next reconnect attempt.
            }
        }
    }

    public void Dispose()
    {
        _client.ConnectionChanged -= OnConnectionChanged;
        SessionQueue? session;
        lock (_gate)
        {
            session = _session;
            _session = null;
        }
        session?.Cancel();
    }

    private static long ToTicks(double seconds) =>
        (long)(Math.Max(0, seconds) * 10_000_000.0);

    private sealed class SessionQueue
    {
        public SessionQueue(string id, string key)
        {
            Id = id;
            Key = key;
        }

        public string Id { get; }
        public string Key { get; }
        public object Gate { get; } = new();
        public CancellationTokenSource Cancellation { get; } = new();
        public Task Tail { get; set; } = Task.CompletedTask;
        public bool Closed { get; set; }

        public void Cancel()
        {
            Cancellation.Cancel();
            _ = Tail.ContinueWith(_ => Cancellation.Dispose(), CancellationToken.None,
                TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        }
    }

    private sealed class PendingEntry
    {
        public double Position { get; set; }
        public double Duration { get; set; }
        public bool Paused { get; set; }
        public DateTime Timestamp { get; set; }
    }
}
