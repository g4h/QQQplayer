using Microsoft.Extensions.Logging;
using QQPlayer.Core.Services;
using QQPlayer.Playback.Interop;

namespace QQPlayer.Playback;

/// <summary>
/// Collects upcoming subtitle lines from sidecar files first, then a paused
/// headless mpv instance as fallback, without touching the playback engine.
/// </summary>
public sealed class SubtitleLookahead : IDisposable
{
    private readonly ILogger? _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private MpvInstance? _mpv;
    private string? _loadedPath;
    private int _loadedSid;
    private string? _cueMediaPath;
    private string? _cueFile;
    private IReadOnlyList<SubtitleCue> _cues = Array.Empty<SubtitleCue>();
    private bool _disposed;
    private const int MpvMaxLines = 8;

    public SubtitleLookahead(ILogger? logger = null)
    {
        _logger = logger;
    }

    public async Task<IReadOnlyList<string>> CollectUpcomingAsync(
        string mediaPath,
        int sid,
        string? externalFile,
        double fromSeconds,
        string? currentText,
        int count,
        double maxAheadSeconds = 0,
        CancellationToken ct = default)
    {
        if (_disposed || string.IsNullOrWhiteSpace(mediaPath) || count <= 0)
            return Array.Empty<string>();

        var fromFile = CollectUpcomingFast(mediaPath, externalFile, fromSeconds, currentText, count, maxAheadSeconds);
        if (fromFile.Count > 0)
            return fromFile;

        await _gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var mpvCount = Math.Min(count, MpvMaxLines);
            return await CollectFromMpvAsync(mediaPath, sid, externalFile, fromSeconds, currentText, mpvCount, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogDebug(ex, "Subtitle lookahead failed for {Path}", mediaPath);
            ResetMpv();
            return Array.Empty<string>();
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>Sidecar only — does not spin up a second mpv, so it is safe on the current-cue path.</summary>
    public IReadOnlyList<string> CollectUpcomingFast(
        string mediaPath,
        string? externalFile,
        double fromSeconds,
        string? currentText,
        int count,
        double maxAheadSeconds = 0)
    {
        if (_disposed || string.IsNullOrWhiteSpace(mediaPath) || count <= 0)
            return Array.Empty<string>();
        return CollectFromSidecar(mediaPath, externalFile, fromSeconds, currentText, count, maxAheadSeconds);
    }

    public void Reset()
    {
        _cueMediaPath = null;
        _cueFile = null;
        _cues = Array.Empty<SubtitleCue>();
        var entered = false;
        try { entered = _gate.Wait(500); } catch { }
        try
        {
            ResetMpv();
        }
        finally
        {
            if (entered)
            {
                try { _gate.Release(); } catch { }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _cueMediaPath = null;
        _cueFile = null;
        _cues = Array.Empty<SubtitleCue>();
        var entered = false;
        try { entered = _gate.Wait(1000); } catch { }
        try
        {
            ResetMpv();
            try { _mpv?.Dispose(); } catch { }
            _mpv = null;
        }
        finally
        {
            if (entered)
            {
                try { _gate.Release(); } catch { }
            }
            try { _gate.Dispose(); } catch { }
        }
    }

    private IReadOnlyList<string> CollectFromSidecar(
        string mediaPath,
        string? externalFile,
        double fromSeconds,
        string? currentText,
        int count,
        double maxAheadSeconds = 0)
    {
        var file = SubtitleCueParser.FindBestSidecar(mediaPath, externalFile);
        if (file is null) return Array.Empty<string>();

        if (!string.Equals(_cueMediaPath, mediaPath, StringComparison.OrdinalIgnoreCase)
            || !string.Equals(_cueFile, file, StringComparison.OrdinalIgnoreCase)
            || _cues.Count == 0)
        {
            _cues = SubtitleCueParser.ParseFile(file);
            _cueMediaPath = mediaPath;
            _cueFile = file;
            _logger?.LogInformation("Parsed {Count} subtitle cues from {File}", _cues.Count, file);
        }

        return SubtitleCueParser.GetUpcoming(_cues, fromSeconds, currentText, count, maxAheadSeconds);
    }

    private async Task<IReadOnlyList<string>> CollectFromMpvAsync(
        string mediaPath,
        int sid,
        string? externalFile,
        double fromSeconds,
        string? currentText,
        int count,
        CancellationToken ct)
    {
        var mpv = EnsureInstance();
        if (!string.Equals(_loadedPath, mediaPath, StringComparison.OrdinalIgnoreCase))
        {
            if (!await LoadFileAsync(mpv, mediaPath, ct).ConfigureAwait(false))
                return Array.Empty<string>();
            _loadedPath = mediaPath;
            _loadedSid = 0;
            if (!string.IsNullOrWhiteSpace(externalFile) && File.Exists(externalFile))
            {
                mpv.TryCommand("sub-add", externalFile, "select");
                await Task.Delay(80, ct).ConfigureAwait(false);
            }
        }

        mpv.SetPropertyFlag("pause", true);
        mpv.SetPropertyFlag("sub-visibility", true);
        var resolvedSid = sid > 0 ? sid : ReadFirstSubtitleId(mpv);
        if (resolvedSid > 0 && _loadedSid != resolvedSid)
        {
            mpv.SetPropertyString("sid", resolvedSid.ToString());
            _loadedSid = resolvedSid;
            await Task.Delay(60, ct).ConfigureAwait(false);
        }
        else if (resolvedSid <= 0)
        {
            mpv.SetPropertyString("sid", "auto");
            await Task.Delay(60, ct).ConfigureAwait(false);
        }

        if (fromSeconds > 0.05)
            mpv.SetPropertyDouble("time-pos", fromSeconds);
        await Task.Delay(80, ct).ConfigureAwait(false);

        var current = SubtitleText.Normalize(currentText);
        var lines = new List<string>(count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (current.Length > 0)
            seen.Add(SubtitleText.Fingerprint(current));

        var text = await PollSubTextAsync(mpv, 350, ct).ConfigureAwait(false);
        TryAddLine(text, current, seen, lines, count);

        for (var i = 0; i < count + 4 && lines.Count < count; i++)
        {
            ct.ThrowIfCancellationRequested();
            var previous = text;
            var jumped = false;
            if (mpv.TryCommand("sub-seek", "1") >= 0)
            {
                text = await PollChangedSubTextAsync(mpv, previous, 280, ct).ConfigureAwait(false);
                jumped = !string.Equals(text, previous, StringComparison.Ordinal);
            }

            if (!jumped)
            {
                var pos = mpv.GetPropertyDouble("time-pos") ?? fromSeconds;
                var subEnd = mpv.GetPropertyDouble("sub-end");
                var nextPos = subEnd is > 0 and var end && end > pos
                    ? end + 0.05
                    : pos + 0.4;
                mpv.SetPropertyDouble("time-pos", nextPos);
                text = await PollChangedSubTextAsync(mpv, previous, 280, ct).ConfigureAwait(false);
            }

            TryAddLine(text, current, seen, lines, count);
        }

        if (lines.Count == 0)
            _logger?.LogDebug("Subtitle lookahead collected 0 lines for {Path} sid={Sid}", mediaPath, sid);
        return lines;
    }

    private static void TryAddLine(
        string text,
        string current,
        HashSet<string> seen,
        List<string> lines,
        int count)
    {
        if (lines.Count >= count) return;
        if (!SubtitleText.ShouldTranslate(text, out var cleaned)) return;
        if (current.Length > 0 && string.Equals(cleaned, current, StringComparison.Ordinal))
            return;
        if (!seen.Add(SubtitleText.Fingerprint(cleaned))) return;
        lines.Add(cleaned);
    }

    private void ResetMpv()
    {
        _loadedPath = null;
        _loadedSid = 0;
        try { _mpv?.TryCommand("stop"); } catch { }
    }

    private MpvInstance EnsureInstance()
    {
        if (_mpv is not null) return _mpv;
        var mpv = new MpvInstance(_logger);
        mpv.SetOption("vo", "null");
        mpv.SetOption("ao", "null");
        mpv.SetOption("hwdec", "no");
        mpv.SetOption("terminal", "no");
        mpv.SetOption("osc", "no");
        mpv.SetOption("osd-level", "0");
        mpv.SetOption("idle", "yes");
        mpv.SetOption("pause", "yes");
        mpv.SetOption("sub-auto", "fuzzy");
        mpv.SetOption("keep-open", "yes");
        mpv.Initialize();
        try { mpv.SetPropertyFlag("sub-visibility", true); } catch { }
        try { mpv.SetPropertyString("hr-seek", "yes"); } catch { }
        mpv.StartEventPump();
        _mpv = mpv;
        return mpv;
    }

    private static int ReadFirstSubtitleId(MpvInstance mpv)
    {
        var count = mpv.GetPropertyInt64("track-list/count") ?? 0;
        for (var i = 0; i < count; i++)
        {
            var type = mpv.GetPropertyString($"track-list/{i}/type") ?? string.Empty;
            if (type != "sub") continue;
            var id = (int)(mpv.GetPropertyInt64($"track-list/{i}/id") ?? 0);
            if (id > 0) return id;
        }
        return 0;
    }

    private static async Task<string> PollSubTextAsync(MpvInstance mpv, int timeoutMs, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var text = SubtitleText.Normalize(mpv.GetPropertyString("sub-text"));
            if (text.Length > 0) return text;
            await Task.Delay(30, ct).ConfigureAwait(false);
        }
        return SubtitleText.Normalize(mpv.GetPropertyString("sub-text"));
    }

    private static async Task<string> PollChangedSubTextAsync(
        MpvInstance mpv, string previous, int timeoutMs, CancellationToken ct)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var text = SubtitleText.Normalize(mpv.GetPropertyString("sub-text"));
            if (text.Length > 0 && !string.Equals(text, previous, StringComparison.Ordinal))
                return text;
            await Task.Delay(30, ct).ConfigureAwait(false);
        }
        return SubtitleText.Normalize(mpv.GetPropertyString("sub-text"));
    }

    private static async Task<bool> LoadFileAsync(MpvInstance mpv, string path, CancellationToken ct)
    {
        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnLoaded() => done.TrySetResult(true);
        void OnEnd(int reason, int _)
        {
            if (reason == MpvNative.END_FILE_REASON_ERROR)
                done.TrySetResult(false);
        }
        mpv.OnFileLoaded += OnLoaded;
        mpv.OnEndFile += OnEnd;
        try
        {
            if (mpv.TryCommand("loadfile", path, "replace") < 0)
                return false;
            using var reg = ct.Register(() => done.TrySetCanceled(ct));
            var finished = await Task.WhenAny(done.Task, Task.Delay(8000, ct)).ConfigureAwait(false);
            return finished == done.Task && await done.Task.ConfigureAwait(false);
        }
        finally
        {
            mpv.OnFileLoaded -= OnLoaded;
            mpv.OnEndFile -= OnEnd;
        }
    }
}
