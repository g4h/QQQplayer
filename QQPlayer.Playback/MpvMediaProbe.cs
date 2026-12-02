using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using QQPlayer.Core.Services;

namespace QQPlayer.Playback;

/// <summary>Probes container/codec metadata with a small pool of headless libmpv instances.</summary>
public sealed class MpvMediaProbe : IMediaProbe, IDisposable
{
    private const int PoolSize = 2;
    private readonly ILogger? _logger;
    private readonly SemaphoreSlim _gate = new(PoolSize, PoolSize);
    private readonly ConcurrentQueue<int> _availableSlots = new();
    private readonly MpvInstance?[] _pool = new MpvInstance?[PoolSize];
    private volatile bool _disposed;

    public MpvMediaProbe(ILogger? logger = null)
    {
        _logger = logger;
        for (var i = 0; i < PoolSize; i++)
            _availableSlots.Enqueue(i);
    }

    public async Task<MediaProbeResult?> ProbeAsync(string filePath, CancellationToken ct = default)
    {
        if (_disposed) return null;
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        if (_disposed || !_availableSlots.TryDequeue(out var slot))
        {
            try { _gate.Release(); } catch { }
            return null;
        }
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
                if (finished != done.Task)
                {
                    try { mpv.TryCommand("stop"); } catch { }
                    return null;
                }
                if (!await done.Task) return null;
            }
            catch (OperationCanceledException)
            {
                try { mpv.TryCommand("stop"); } catch { }
                throw;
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
            _availableSlots.Enqueue(slot);
            try { _gate.Release(); } catch { }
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
        if (_disposed) return;
        _disposed = true;
        var acquired = 0;
        for (var i = 0; i < PoolSize; i++)
        {
            try
            {
                if (_gate.Wait(TimeSpan.FromSeconds(2)))
                    acquired++;
                else
                    break;
            }
            catch
            {
                break;
            }
        }

        if (acquired == PoolSize)
        {
            for (var i = 0; i < PoolSize; i++) Reset(i);
            try { _gate.Dispose(); } catch { }
        }
        else
        {
            while (_availableSlots.TryDequeue(out var slot))
                Reset(slot);
        }
    }
}
