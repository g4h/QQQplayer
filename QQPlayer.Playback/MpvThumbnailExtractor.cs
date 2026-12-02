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
    private readonly MpvInstance?[] _pool = new MpvInstance?[PoolSize];
    private readonly object[] _locks = new object[PoolSize];
    private int _next;
    private volatile bool _disposed;

    public MpvThumbnailExtractor(ILogger? logger = null)
    {
        _logger = logger;
        for (var i = 0; i < PoolSize; i++) _locks[i] = new object();
    }

    public bool ExtractThumbnail(string videoPath, string outputPath, TimeSpan? at = null)
    {
        if (_disposed) return false;
        if (!_gate.Wait(TimeSpan.FromSeconds(20))) return false;
        if (_disposed)
        {
            try { _gate.Release(); } catch { }
            return false;
        }
        var slot = Math.Abs(Interlocked.Increment(ref _next) % PoolSize);
        try
        {
            lock (_locks[slot])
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
                        mpv.TryCommand("seek", seek.ToString("0.###", CultureInfo.InvariantCulture), "absolute");

                    try { File.Delete(outputPath); } catch { }
                    if (mpv.TryCommand("screenshot-to-file", outputPath) < 0) return false;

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
        _disposed = true;
        for (var i = 0; i < PoolSize; i++)
        {
            try { _gate.Wait(TimeSpan.FromSeconds(2)); } catch { }
        }
        for (var i = 0; i < PoolSize; i++)
        {
            lock (_locks[i]) Reset(i);
        }
        try { _gate.Dispose(); } catch { }
    }
}
