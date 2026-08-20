using Microsoft.Extensions.Logging;

namespace QQPlayer.Playback;

public enum InterpolationLevel
{
    Off = 0,
    Standard = 1,
    Smooth = 2,
    Nvof = 3,
    TensorRtRife = 4
}

/// <summary>
/// Frame-interpolation engine interface.
/// </summary>
public interface IFrameInterpolationEngine
{
    string Name { get; }
    bool IsAvailable { get; }
    bool Enabled { get; set; }
    InterpolationLevel Level { get; set; }
}

/// <summary>
/// Enhancement pipeline: decode mode, d3d11vpp upscaling (RTX VSR), RIFE TensorRT & NVOF interpolation.
/// All settings are applied through mpv properties/commands so the engine stays decoupled.
/// </summary>
public sealed class EnhancementPipeline
{
    private readonly MpvPlayer _player;
    private readonly ILogger? _logger;
    private readonly RifeTensorRtEngine _rifeEngine;

    public HwDecMode DecodeMode { get; set; } = HwDecMode.Auto;
    public bool UpscaleEnabled { get; set; }
    public bool HdrEnabled { get; set; }
    public InterpolationLevel Interpolation { get; set; } = InterpolationLevel.Off;
    public RifeTensorRtEngine RifeEngine => _rifeEngine;
    public IFrameInterpolationEngine InterpolationEngine => _rifeEngine;

    public EnhancementPipeline(MpvPlayer player, ILogger? logger = null)
    {
        _player = player;
        _logger = logger;
        _rifeEngine = new RifeTensorRtEngine(logger);
    }

    /// <summary>Applies decode mode for the next file load.</summary>
    public void ApplyDecodeMode() => _player.SetDecodeMode(DecodeMode);

    /// <summary>Applies VSR / RTX HDR through the D3D11 video processor.</summary>
    public void ApplyUpscale() => ApplyEnhanceFilters();

    public void ApplyHdr() => ApplyEnhanceFilters();

    /// <summary>
    /// Applies interpolation, VSR and HDR together.
    /// NVIDIA AI interpolation runs at source resolution first; RTX VSR upscales afterwards.
    /// </summary>
    public void ApplyInterpolation() => ApplyEnhanceFilters();

    /// <summary>Applies every live-adjustable setting (called after a file loads).</summary>
    public void ApplyAll() => ApplyEnhanceFilters();

    private void ApplyEnhanceFilters()
    {
        var level = Interpolation;
        try
        {
            string? vsScript = null;
            var useDisplayInterp = false;
            var tscale = "oversample";

            if (level is InterpolationLevel.Standard or InterpolationLevel.Smooth)
            {
                useDisplayInterp = true;
                tscale = level == InterpolationLevel.Smooth ? "mitchell" : "oversample";
            }
            else if (level is InterpolationLevel.Nvof or InterpolationLevel.TensorRtRife)
            {
                var width = _player.GetVideoWidth();
                // No clip yet: never attach VapourSynth at process start. Doing so makes the
                // next loadfile initialize TRT as part of opening the decoder and freeze the UI.
                if (width <= 0)
                {
                    _logger?.LogInformation("Defer {Level} until a file is loaded (no video size yet).", level);
                    _player.SetInterpolation(false, "oversample");
                    _player.SetEnhanceFilterChain(null, UpscaleEnabled, HdrEnabled);
                    return;
                }

                // 4K TensorRT RIFE compiles a new engine per resolution; mpv.log stopped at
                // "vapoursynth using 1 concurrent requests" for 3628x2160 and never returned.
                if (level == InterpolationLevel.TensorRtRife && width >= 2560)
                {
                    _logger?.LogWarning(
                        "Skip TensorRT RIFE for {Width}x{Height}: first engine build at this size hangs mpv for minutes. Using mitchell.",
                        width, _player.GetVideoHeight());
                    useDisplayInterp = true;
                    tscale = "mitchell";
                }
                else if (_rifeEngine.CheckAvailability(level))
                {
                    var scriptPath = _rifeEngine.GenerateScript(level);
                    if (!string.IsNullOrWhiteSpace(scriptPath) && File.Exists(scriptPath))
                        vsScript = scriptPath;
                }

                if (vsScript is null && !useDisplayInterp)
                {
                    _logger?.LogWarning("{Level} runtime is not ready; falling back to mitchell. VSR/HDR still applied.", level);
                    useDisplayInterp = true;
                    tscale = "mitchell";
                }
            }

            _player.SetInterpolation(useDisplayInterp, tscale);

            if (vsScript is not null)
                _rifeEngine.PrepareProcessEnvironment();

            var ok = _player.SetEnhanceFilterChain(vsScript, UpscaleEnabled, HdrEnabled);
            if (!ok && (UpscaleEnabled || HdrEnabled) && vsScript is null)
            {
                UpscaleEnabled = false;
                HdrEnabled = false;
                _logger?.LogWarning("d3d11vpp unavailable; upscale/HDR disabled");
            }
            else if (vsScript is not null)
            {
                _logger?.LogInformation(
                    "Enhance chain: {Interp}{Vsr}{Hdr}",
                    level,
                    UpscaleEnabled ? " + VSR" : "",
                    HdrEnabled ? " + HDR" : "");
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to apply enhance filters for {Level}", level);
        }
    }

    /// <summary>
    /// Computes accurate performance description and filter output FPS for the active interpolation mode.
    /// </summary>
    public (string Description, double FilterFps) GetInterpolationStats(double srcFps, double displayFps)
    {
        switch (Interpolation)
        {
            case InterpolationLevel.Off:
                return ("已关闭 (直通输出)", srcFps);

            case InterpolationLevel.Standard:
                return ($"基础平滑 (mpv oversample ➔ {displayFps:F0}Hz 匹配)", srcFps);

            case InterpolationLevel.Smooth:
                return ($"高刷平滑 (mpv mitchell ➔ {displayFps:F0}Hz 匹配)", srcFps);

            case InterpolationLevel.Nvof:
                if (_rifeEngine.CheckAvailability(InterpolationLevel.Nvof))
                {
                    var target = srcFps > 0 ? srcFps * 2 : 60.0;
                    var runtimeDir = _rifeEngine.GetPrimaryRuntimeDirectory();
                    var usingNvofDll = File.Exists(Path.Combine(runtimeDir, "plugins", "vs_nvof.dll"))
                        || File.Exists(Path.Combine(runtimeDir, "plugins", "vapoursynth-nvof.dll"));
                    var label = usingNvofDll
                        ? $"⚡ NVIDIA NVOF 硬件光流 (2× ➔ {target:F1} fps)"
                        : $"⚡ NCNN RIFE 2× (无 vs_nvof.dll，➔ {target:F1} fps)";
                    return (label, target);
                }
                else
                {
                    return ("⚡ NVOF/NCNN 未就绪，已回退至高刷平滑（滤镜帧率不变）", srcFps);
                }

            case InterpolationLevel.TensorRtRife:
                if (_player.GetVideoWidth() >= 2560)
                {
                    return ($"🧠 TensorRT RIFE 已跳过（片源 {_player.GetVideoWidth()}×{_player.GetVideoHeight()}，4K 首次编引擎会卡死；已用时间平滑）", srcFps);
                }
                if (_rifeEngine.CheckAvailability(InterpolationLevel.TensorRtRife))
                {
                    var target = _rifeEngine.TargetMode switch
                    {
                        "2x" => (srcFps > 0 ? srcFps * 2 : 60.0),
                        "60" => 60.0,
                        "120" => 120.0,
                        "144" => 144.0,
                        _ => (double.TryParse(_rifeEngine.TargetMode, out var f) ? f : 60.0)
                    };
                    return ($"🧠 NVIDIA TensorRT RIFE AI ({_rifeEngine.TargetMode} ➔ {target:F1} fps)", target);
                }
                else
                {
                    return ($"🧠 NVIDIA TensorRT RIFE (未检测到 VapourSynth/RIFE 环境，已回退至高刷平滑)", srcFps);
                }

            default:
                return ("已关闭", srcFps);
        }
    }
}
