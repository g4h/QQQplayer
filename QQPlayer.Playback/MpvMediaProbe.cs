using Microsoft.Extensions.Logging;
using QQPlayer.Core.Services;

namespace QQPlayer.Playback;

/// <summary>Probes container/codec metadata with a small pool of headless libmpv instances.</summary>
public sealed class MpvMediaProbe : IMediaProbe, IDisposable
{
    private const int PoolSize = 2;
    private readonly ILogger? _logger;
    private readonly SemaphoreSlim _gate = new(PoolSize, PoolSize);
    private readonly MpvInstance?[] _pool = new MpvInstance?[PoolSize];
    private int _next;

    public MpvMediaProbe(ILogger? logger = null)
    {
        _logger = logger;
    }

    public async Task<MediaProbeResult?> ProbeAsync(string filePath, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        var slot = Interlocked.Increment(ref _next) % PoolSize;
        try
        {
            var mpv = EnsureInstance(slot);
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            void OnLoaded() => done.TrySetResult(true);
            void OnEnd(int reason, int _)
            {
                if (reason == Interop.MpvNative.END_FILE_REASON_ERROR)
                    done.TrySetResult(false);
            }
            mpv.OnFileLoaded += OnLoaded;
            mpv.OnEndFile += OnEnd;
            try
            {
                if (mpv.TryCommand("loadfile", filePath, "replace") < 0) return null;
                using var reg = ct.Register(() => done.TrySetCanceled(ct));
                var finished = await Task.WhenAny(done.Task, Task.Delay(5000, ct));
                if (finished != done.Task || !await done.Task) return null;
            }
            finally
            {
                mpv.OnFileLoaded -= OnLoaded;
                mpv.OnEndFile -= OnEnd;
            }

            return new MediaProbeResult(
                mpv.GetPropertyDouble("duration"),
                (int?)mpv.GetPropertyInt64("width") ?? (int?)mpv.GetPropertyDouble("width"),
                (int?)mpv.GetPropertyInt64("height") ?? (int?)mpv.GetPropertyDouble("height"),
                mpv.GetPropertyString("video-codec"),
                mpv.GetPropertyString("audio-codec"));
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Probe failed for {File}", filePath);
            Reset(slot);
            return null;
        }
        finally
        {
            _gate.Release();
        }
    }

    private MpvInstance EnsureInstance(int slot)
    {
        if (_pool[slot] is { } existing) return existing;
        var mpv = new MpvInstance(_logger);
        mpv.SetOption("vo", "null");
        mpv.SetOption("ao", "null");
        mpv.SetOption("hwdec", "no");
        mpv.SetOption("terminal", "no");
        mpv.SetOption("osc", "no");
        mpv.SetOption("idle", "yes");
        mpv.Initialize();
        mpv.StartEventPump();
        _pool[slot] = mpv;
        return mpv;
    }

    private void Reset(int slot)
    {
        try { _pool[slot]?.Dispose(); } catch { }
        _pool[slot] = null;
    }

    public void Dispose()
    {
        for (var i = 0; i < PoolSize; i++) Reset(i);
        try { _gate.Dispose(); } catch { }
    }
}
