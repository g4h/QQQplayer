using System.Globalization;
using Microsoft.Extensions.Logging;
using QQPlayer.Core.Services;

namespace QQPlayer.Playback;

/// <summary>Probes container/codec metadata with a headless libmpv instance.</summary>
public sealed class MpvMediaProbe : IMediaProbe
{
    private readonly ILogger? _logger;

    public MpvMediaProbe(ILogger? logger = null)
    {
        _logger = logger;
    }

    public async Task<MediaProbeResult?> ProbeAsync(string filePath, CancellationToken ct = default)
    {
        using var mpv = new MpvInstance(_logger);
        try
        {
            mpv.SetOption("vo", "null");
            mpv.SetOption("ao", "null");
            mpv.SetOption("hwdec", "no");
            mpv.SetOption("terminal", "no");
            mpv.SetOption("demuxer-thread", "no");
            mpv.Initialize();
        }
        catch (InvalidOperationException)
        {
            return null;
        }

        var err = mpv.TryCommand("loadfile", filePath, "replace");
        if (err < 0) return null;

        // Poll until metadata is available or the file failed to load.
        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline)
        {
            ct.ThrowIfCancellationRequested();
            var duration = mpv.GetPropertyDouble("duration");
            if (duration is not null and > 0)
            {
                return new MediaProbeResult(
                    duration,
                    (int?)mpv.GetPropertyInt64("width") ?? (int?)mpv.GetPropertyDouble("width"),
                    (int?)mpv.GetPropertyInt64("height") ?? (int?)mpv.GetPropertyDouble("height"),
                    mpv.GetPropertyString("video-codec"),
                    mpv.GetPropertyString("audio-codec"));
            }
            await Task.Delay(50, ct);
        }
        return null;
    }
}
