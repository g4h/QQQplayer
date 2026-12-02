using Microsoft.Extensions.Logging;
using QQPlayer.Playback.Interpolation;

namespace QQPlayer.Playback;

public enum InterpolationLevel
{
    Off = 0,
    Standard = 1,
    Smooth = 2,
    GpuOpticalFlow = 3,
    AiRife = 4,

    // Compatibility aliases for persisted settings
    Nvof = GpuOpticalFlow,
    TensorRtRife = AiRife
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
/// Enhancement pipeline: zero-copy hardware decoding, d3d11vpp upscaling/HDR (RTX VSR/HDR),
/// and GPU zero-copy post-processing frame interpolation (DirectML RIFE / D3D12 HLSL Optical Flow).
/// </summary>
public sealed class EnhancementPipeline : IDisposable
{
    private readonly MpvPlayer _player;
    private readonly ILogger? _logger;
    private readonly RifeTensorRtEngine _rifeEngine;
    private readonly GpuInterpolationPresenter _presenter;

    private IntPtr _mpvHwnd;
    private IntPtr _presenterHwnd;
    private int _viewportW = 1280;
    private int _viewportH = 720;
    private bool _surfaceVisible;
    private bool _postProcessActive;
    private bool _disposed;

    public HwDecMode DecodeMode { get; set; } = HwDecMode.Auto;
    public bool UpscaleEnabled { get; set; }
    public bool HdrEnabled { get; set; }
    public InterpolationLevel Interpolation { get; set; } = InterpolationLevel.Off;
    public RifeTensorRtEngine RifeEngine => _rifeEngine;
    public IFrameInterpolationEngine InterpolationEngine => _rifeEngine;
    public GpuInterpolationPresenter Presenter => _presenter;
    public bool IsPostProcessActive => _postProcessActive;

    /// <summary>Notifies the video host to show/hide the presenter surface above the mpv surface.</summary>
    public event Action<bool>? PostProcessActiveChanged;

    public EnhancementPipeline(MpvPlayer player, ILogger? logger = null)
    {
        _player = player;
        _logger = logger;
        _rifeEngine = new RifeTensorRtEngine(logger);
        _presenter = new GpuInterpolationPresenter(logger);
        _presenter.OutputReadyChanged += SetPostProcessState;

        _player.SeekIssued += () => _presenter.ResetFrameHistory();
        _player.PauseChanged += paused => _presenter.SetPaused(paused);
    }

    public void AttachSurfaces(IntPtr mpvHwnd, IntPtr presenterHwnd)
    {
        _mpvHwnd = mpvHwnd;
        _presenterHwnd = presenterHwnd;
        if (_postProcessActive && _surfaceVisible && mpvHwnd != IntPtr.Zero && presenterHwnd != IntPtr.Zero)
            ApplyEnhanceFilters();
    }

    public void NotifyViewport(int width, int height, bool visible)
    {
        if (width > 0 && height > 0)
        {
            _viewportW = width;
            _viewportH = height;
            _presenter.ResizePresenter(width, height);
        }

        var wasVisible = _surfaceVisible;
        _surfaceVisible = visible;
        if (!visible)
        {
            _presenter.Stop();
            SetPostProcessState(false);
        }
        else if (!wasVisible && IsAiInterpolationLevel(Interpolation))
        {
            ApplyEnhanceFilters();
        }
    }

    public void NotifyPlaybackStopped()
    {
        _presenter.Stop();
        SetPostProcessState(false);
    }

    private static bool IsAiInterpolationLevel(InterpolationLevel level)
        => level is InterpolationLevel.GpuOpticalFlow or InterpolationLevel.AiRife;

    /// <summary>Applies zero-copy decode mode for the next file load.</summary>
    public void ApplyDecodeMode()
    {
        _player.SetDecodeMode(DecodeMode);
    }

    public void ApplyUpscale() => ApplyEnhanceFilters();
    public void ApplyHdr() => ApplyEnhanceFilters();
    public void ApplyInterpolation() => ApplyEnhanceFilters();
    public void ApplyAll() => ApplyEnhanceFilters();

    private void ApplyEnhanceFilters()
    {
        if (_disposed) return;
        var level = Interpolation;
        try
        {
            _player.SetDecodeMode(DecodeMode);

            // VSR / RTX HDR run natively on D3D11 surfaces inside mpv and remain compatible with post-process AI interpolation.
            var ok = _player.SetVideoEnhancements(UpscaleEnabled, HdrEnabled);
            if (!ok && (UpscaleEnabled || HdrEnabled))
            {
                UpscaleEnabled = false;
                HdrEnabled = false;
                _logger?.LogWarning("d3d11vpp unavailable; upscale/HDR disabled");
            }

            if (level is InterpolationLevel.Standard or InterpolationLevel.Smooth)
            {
                _presenter.Stop();
                SetPostProcessState(false);
                var tscale = level == InterpolationLevel.Smooth ? "mitchell" : "oversample";
                _player.SetInterpolation(true, tscale);
                return;
            }

            if (!IsAiInterpolationLevel(level))
            {
                _presenter.Stop();
                SetPostProcessState(false);
                _player.SetInterpolation(false, "oversample");
                return;
            }

            // GPU zero-copy post-process interpolation (Level 3 or Level 4)
            _player.SetInterpolation(false, "oversample");
            _player.SetVideoSync("audio");

            var srcFps = _player.GetSourceFps();
            var dispFps = _player.GetDisplayFps();
            var modelPath = level == InterpolationLevel.AiRife ? _rifeEngine.ResolveActiveOnnxModelPath() : null;
            var backend = level == InterpolationLevel.AiRife && modelPath != null
                ? GpuInterpBackendKind.DirectMlRife
                : GpuInterpBackendKind.OpticalFlow;

            _presenter.Configure(backend, _rifeEngine.TargetMode, modelPath, srcFps, dispFps);

            if (_surfaceVisible && _mpvHwnd != IntPtr.Zero && _presenterHwnd != IntPtr.Zero)
            {
                if (!_presenter.Start(_mpvHwnd, _presenterHwnd, _viewportW, _viewportH))
                    SetPostProcessState(false);
                // SetPostProcessState(true) is triggered asynchronously by _presenter.OutputReadyChanged once the first frame presents.
                _logger?.LogInformation(
                    "GPU zero-copy interpolation active: {Backend} (requested={Level}, VSR={Vsr}, HDR={Hdr})",
                    backend, level, UpscaleEnabled, HdrEnabled);
            }
            else
            {
                _presenter.Stop();
                SetPostProcessState(false);
            }
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Failed to apply enhance filters for {Level}", level);
            SetPostProcessState(false);
        }
    }

    private void SetPostProcessState(bool active)
    {
        if (_postProcessActive == active) return;
        _postProcessActive = active;
        PostProcessActiveChanged?.Invoke(active);
    }

    public (string Description, double FilterFps) GetInterpolationStats(double srcFps, double displayFps, string? vfChain = null)
    {
        var tel = _presenter.GetTelemetry();
        var target = _rifeEngine.TargetMode switch
        {
            "2x" => Math.Min(displayFps > 24 ? displayFps : 120, srcFps > 0 ? srcFps * 2 : 60.0),
            "60" => 60.0,
            "120" => 120.0,
            "144" => 144.0,
            "display" => (displayFps > 24 ? displayFps : 60.0),
            _ => (double.TryParse(_rifeEngine.TargetMode, out var f) ? f : 60.0)
        };

        switch (Interpolation)
        {
            case InterpolationLevel.Off:
                return ("已关闭 (直通输出)", srcFps);

            case InterpolationLevel.Standard:
                return ($"基础平滑 (mpv oversample ➔ {displayFps:F0}Hz 匹配)", srcFps);

            case InterpolationLevel.Smooth:
                return ($"高刷平滑 (mpv mitchell ➔ {displayFps:F0}Hz 匹配)", srcFps);

            case InterpolationLevel.GpuOpticalFlow:
            case InterpolationLevel.AiRife:
                if (!tel.IsActive)
                {
                    var hint = string.IsNullOrEmpty(tel.LastError) ? "等待视频画面" : tel.LastError;
                    return ($"⏳ GPU 插帧待命中 ({hint})", srcFps);
                }

                var fps = tel.MeasuredOutputFps > 1 ? tel.MeasuredOutputFps : target;
                var scaleTag = tel.InferenceScale < 0.99f ? $" [{tel.InferenceScale:P0}缩放]" : "";
                var fallbackTag = Interpolation == InterpolationLevel.AiRife && _rifeEngine.ResolveActiveOnnxModelPath() is null
                    ? " (未下ONNX模型，自动使用光流)"
                    : string.Empty;
                return ($"⚡ {tel.ActiveBackendName}{fallbackTag} · {fps:F1} fps · {tel.AvgInferenceMs:F1}ms/帧{scaleTag}", fps);

            default:
                return ("已关闭", srcFps);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _presenter.Dispose();
    }
}
