using System.Collections.Concurrent;
using System.Globalization;
using Microsoft.Extensions.Logging;
using QQPlayer.Core.Services;
using QQPlayer.Playback.Interop;

namespace QQPlayer.Playback;

/// <summary>
/// Extracts representative frames via a small pool of headless libmpv instances so
/// background thumbnail generation can proceed concurrently.
/// </summary>
public sealed class MpvThumbnailExtractor : IThumbnailExtractor, IDisposable
{
    private const int PoolSize = 2;
    private readonly ILogger? _logger;
    private readonly SemaphoreSlim _gate = new(PoolSize, PoolSize);
    private readonly ConcurrentQueue<int> _availableSlots = new();
    private readonly MpvInstance?[] _pool = new MpvInstance?[PoolSize];
    private volatile bool _disposed;

    public MpvThumbnailExtractor(ILogger? logger = null)
    {
        _logger = logger;
        for (var i = 0; i < PoolSize; i++) _availableSlots.Enqueue(i);
    }

    public bool ExtractThumbnail(string videoPath, string outputPath, TimeSpan? at = null)
    {
        if (_disposed) return false;
        if (!_gate.Wait(TimeSpan.FromSeconds(20))) return false;
        if (_disposed || !_availableSlots.TryDequeue(out var slot))
        {
            try { _gate.Release(); } catch { }
            return false;
        }
        try
        {
            try
            {
                var mpv = EnsureInstance(slot);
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
                    if (mpv.TryCommand("loadfile", videoPath, "replace") < 0) return false;
                    if (!done.Task.Wait(TimeSpan.FromSeconds(15)) || !done.Task.Result) return false;
                }
                finally
                {
                    mpv.OnFileLoaded -= OnLoaded;
                    mpv.OnEndFile -= OnEnd;
                }

                var duration = mpv.GetPropertyDouble("duration") ?? 0;
                var seek = at?.TotalSeconds ?? (duration > 20 ? 10 : Math.Max(0, duration * 0.1));
                if (seek > 0)
                    mpv.TryCommand("seek", seek.ToString("0.###", CultureInfo.InvariantCulture), "absolute+keyframes");

                try { File.Delete(outputPath); } catch { }
                if (mpv.TryCommand("screenshot-to-file", outputPath, "video") < 0) return false;

                for (var i = 0; i < 40; i++)
                {
                    if (File.Exists(outputPath))
                    {
                        try
                        {
                            var fi = new FileInfo(outputPath);
                            if (fi.Length > 100) return true;
                        }
                        catch { }
                    }
                    Thread.Sleep(25);
                }
                return File.Exists(outputPath) && new FileInfo(outputPath).Length > 100;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Thumbnail extraction failed for {Video}", videoPath);
                try { if (File.Exists(outputPath)) File.Delete(outputPath); } catch { }
                Reset(slot);
                return false;
            }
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
        try { mpv.SetOption("vf", "lavfi=[scale='min(480,iw)':-2]"); } catch { }
        try { mpv.SetOption("screenshot-format", "jpg"); } catch { }
        try { mpv.SetOption("screenshot-jpeg-quality", "82"); } catch { }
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
