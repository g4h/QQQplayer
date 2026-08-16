using System.Globalization;
using Microsoft.Extensions.Logging;
using QQPlayer.Core.Services;
using QQPlayer.Playback.Interop;

namespace QQPlayer.Playback;

/// <summary>Extracts a representative frame via libmpv's lavc image VO (one PNG frame).</summary>
public sealed class MpvThumbnailExtractor : IThumbnailExtractor
{
    private readonly ILogger? _logger;

    public MpvThumbnailExtractor(ILogger? logger = null)
    {
        _logger = logger;
    }

    public bool ExtractThumbnail(string videoPath, string outputPath, TimeSpan? at = null)
    {
        using var mpv = new MpvInstance(_logger);
        try
        {
            // vo=lavc encodes a single frame through libavcodec. The bundled ffmpeg in
            // this libmpv build ships the PNG encoder but not MJPEG, so we output PNG.
            mpv.SetOption("vo", "lavc");
            mpv.SetOption("ovc", "png");
            mpv.SetOption("ao", "null");
            mpv.SetOption("hwdec", "no");
            mpv.SetOption("terminal", "no");
            mpv.SetOption("o", outputPath);
            mpv.SetOption("vf", "scale=320:-2");
            mpv.SetOption("frames", "1");
            if (at is { } t)
            {
                mpv.SetOption("start", t.TotalSeconds.ToString("0.###", CultureInfo.InvariantCulture));
            }
            mpv.Initialize();
        }
        catch (InvalidOperationException ex)
        {
            _logger?.LogWarning(ex, "Thumbnail instance init failed for {Video}", videoPath);
            return false;
        }

        try
        {
            File.Delete(outputPath);
        }
        catch
        {
        }

        var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        int endReason = -1;
        mpv.OnEndFile += (reason, _) => { endReason = reason; done.TrySetResult(true); };
        mpv.StartEventPump();

        if (mpv.TryCommand("loadfile", videoPath, "replace") < 0)
        {
            return false;
        }

        if (!done.Task.Wait(TimeSpan.FromSeconds(20)))
        {
            _logger?.LogWarning("Thumbnail extraction timed out for {Video}", videoPath);
            return false;
        }

        return endReason == MpvNative.END_FILE_REASON_EOF && File.Exists(outputPath) && new FileInfo(outputPath).Length > 0;
    }
}
