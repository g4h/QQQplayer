namespace QQPlayer.Core.Services;

/// <summary>Media technical info probed from a file (via the playback engine).</summary>
public record MediaProbeResult(
    double? Duration,
    int? Width,
    int? Height,
    string? VideoCodec,
    string? AudioCodec);

/// <summary>Probes container/codec metadata without starting user-facing playback.</summary>
public interface IMediaProbe
{
    /// <summary>Probe a file. Returns null when the file cannot be read or has no video stream.</summary>
    Task<MediaProbeResult?> ProbeAsync(string filePath, CancellationToken ct = default);
}
