using Microsoft.Extensions.Logging;
using QQPlayer.Core.Services;

namespace QQPlayer.Playback;

/// <summary>Probes container/codec metadata with a reused headless libmpv instance.</summary>
public sealed class MpvMediaProbe : IMediaProbe, IDisposable
{
    private readonly ILogger? _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private MpvInstance? _mpv;

    public MpvMediaProbe(ILogger? logger = null)
    {
        _logger = logger;
    }

    public async Task<MediaProbeResult?> ProbeAsync(string filePath, CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct);
        try
        {
            var mpv = EnsureInstance();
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
            Reset();
            return null;
        }
        finally
        {
            _gate.Release();
        }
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
        mpv.SetOption("idle", "yes");
        mpv.Initialize();
        mpv.StartEventPump();
        _mpv = mpv;
        return mpv;
    }

    private void Reset()
    {
        try { _mpv?.Dispose(); } catch { }
        _mpv = null;
    }

    public void Dispose()
    {
        if (_gate.Wait(200))
        {
            try { Reset(); }
            finally { _gate.Release(); }
        }
        try { _gate.Dispose(); } catch { }
    }
}
