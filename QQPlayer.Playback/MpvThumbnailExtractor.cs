using System.Globalization;
using Microsoft.Extensions.Logging;
using QQPlayer.Core.Services;
using QQPlayer.Playback.Interop;

namespace QQPlayer.Playback;

/// <summary>Extracts a representative frame via a reused headless libmpv instance.</summary>
public sealed class MpvThumbnailExtractor : IThumbnailExtractor, IDisposable
{
    private readonly ILogger? _logger;
    private readonly object _gate = new();
    private MpvInstance? _mpv;

    public MpvThumbnailExtractor(ILogger? logger = null)
    {
        _logger = logger;
    }

    public bool ExtractThumbnail(string videoPath, string outputPath, TimeSpan? at = null)
    {
        lock (_gate)
        {
            try
            {
                var mpv = EnsureInstance();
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
                Thread.Sleep(250);

                try { File.Delete(outputPath); } catch { }
                if (mpv.TryCommand("screenshot-to-file", outputPath) < 0) return false;

                for (var i = 0; i < 20; i++)
                {
                    if (File.Exists(outputPath) && new FileInfo(outputPath).Length > 0) return true;
                    Thread.Sleep(50);
                }
                return File.Exists(outputPath) && new FileInfo(outputPath).Length > 0;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "Thumbnail extraction failed for {Video}", videoPath);
                Reset();
                return false;
            }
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
        if (!Monitor.TryEnter(_gate, 200)) return;
        try { Reset(); }
        finally { Monitor.Exit(_gate); }
    }
}
