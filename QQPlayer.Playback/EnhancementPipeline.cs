using Microsoft.Extensions.Logging;

namespace QQPlayer.Playback;

public enum InterpolationLevel
{
    Off = 0,
    Standard = 1,
    Smooth = 2
}

/// <summary>
/// Frame-interpolation engine (RIFE via VapourSynth). The interface is reserved per the
/// design doc (P3): vs-rife TensorRT/NCNN is not shipped with v1; an engine configured
/// through the QPLAYER_RIFE_DIR environment variable is wired at runtime.
/// </summary>
public interface IFrameInterpolationEngine
{
    string Name { get; }
    bool IsAvailable { get; }
    bool Enabled { get; set; }
    InterpolationLevel Level { get; set; }
}

/// <summary>Default engine: reports unavailable unless a VapourSynth + vs-rife install is detected.</summary>
public sealed class RifeFrameInterpolationEngine : IFrameInterpolationEngine
{
    public string Name => "RIFE (VapourSynth)";
    public bool IsAvailable { get; }
    public bool Enabled { get; set; }
    public InterpolationLevel Level { get; set; } = InterpolationLevel.Off;

    public RifeFrameInterpolationEngine()
    {
        IsAvailable = IsConfigured();
    }

    /// <summary>
    /// Detection: QPLAYER_RIFE_DIR points at a folder containing vs-mpV-style vapoursynth
    /// scripts, or vapoursynth.dll is loadable from the app directory. Pure opt-in.
    /// </summary>
    private static bool IsConfigured()
    {
        var dir = Environment.GetEnvironmentVariable("QPLAYER_RIFE_DIR");
        if (!string.IsNullOrWhiteSpace(dir) && Directory.Exists(dir)) return true;
        var vs = Path.Combine(AppContext.BaseDirectory, "vapoursynth.dll");
        return File.Exists(vs);
    }
}

/// <summary>
/// Enhancement pipeline: decode mode, d3d11vpp upscaling (RTX VSR), RIFE interpolation.
/// All settings are applied through mpv properties/commands so the engine stays decoupled.
/// </summary>
public sealed class EnhancementPipeline
{
    private readonly MpvPlayer _player;
    private readonly ILogger? _logger;

    public HwDecMode DecodeMode { get; set; } = HwDecMode.Auto;
    public bool UpscaleEnabled { get; set; }
    public bool HdrEnabled { get; set; }
    public InterpolationLevel Interpolation { get; set; } = InterpolationLevel.Off;
    public IFrameInterpolationEngine InterpolationEngine { get; }

    public EnhancementPipeline(MpvPlayer player, ILogger? logger = null)
    {
        _player = player;
        _logger = logger;
        InterpolationEngine = new RifeFrameInterpolationEngine();
    }

    /// <summary>Applies decode mode for the next file load.</summary>
    public void ApplyDecodeMode() => _player.SetDecodeMode(DecodeMode);

    /// <summary>Applies VSR / RTX HDR through the D3D11 video processor.</summary>
    public void ApplyUpscale() => ApplyVideoProcessor();

    public void ApplyHdr() => ApplyVideoProcessor();

    private void ApplyVideoProcessor()
    {
        try
        {
            var ok = _player.SetVideoEnhancements(UpscaleEnabled, HdrEnabled);
            if (!ok)
            {
                UpscaleEnabled = false;
                HdrEnabled = false;
                _logger?.LogWarning("d3d11vpp unavailable; upscale/HDR disabled");
            }
        }
        catch (Exception ex)
        {
            UpscaleEnabled = false;
            HdrEnabled = false;
            _logger?.LogWarning(ex, "Failed to apply d3d11vpp enhancements; upscale/HDR disabled");
        }
    }

    /// <summary>
    /// Applies mpv built-in motion interpolation (interpolation=yes + tscale).
    /// Off = disabled, Standard = oversample, Smooth = mitchell (higher quality).
    /// RIFE remains a reserved engine and is not applied here.
    /// </summary>
    public void ApplyInterpolation()
    {
        var level = Interpolation;
        var enabled = level != InterpolationLevel.Off;
        var tscale = level == InterpolationLevel.Smooth ? "mitchell" : "oversample";
        try
        {
            _player.SetInterpolation(enabled, tscale);
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to set interpolation state");
        }
    }

    /// <summary>Applies every live-adjustable setting (called after a file loads).</summary>
    public void ApplyAll()
    {
        ApplyVideoProcessor();
        ApplyInterpolation();
    }
}
