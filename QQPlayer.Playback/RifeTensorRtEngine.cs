using Microsoft.Extensions.Logging;
using QQPlayer.Playback.Interpolation;

namespace QQPlayer.Playback;

/// <summary>
/// Runtime status for GPU zero-copy frame interpolation (DirectML RIFE + HLSL Optical Flow).
/// </summary>
public sealed class RifeEngineStatus
{
    public bool IsNvidiaGpuDetected { get; set; }
    public string GpuName { get; set; } = "Unknown";
    public bool IsDirectMlReady { get; set; } = true;
    public bool IsOpticalFlowReady { get; set; } = true;
    public bool HasModelWeights { get; set; }
    public string? ResolvedModelPath { get; set; }
    public string RuntimeDirectory { get; set; } = string.Empty;
    public string ActiveModelName { get; set; } = AiInterpolationModelCatalog.DefaultModelId;

    public bool IsReadyForDirectMlRife => IsDirectMlReady && HasModelWeights;
    public bool IsReadyForOpticalFlow => IsOpticalFlowReady;

    // Legacy property aliases preserved for any external callers
    public bool IsVapourSynthInstalled => true;
    public bool IsVsRifeTensorRtInstalled => IsDirectMlReady;
    public bool IsNvofInstalled => IsOpticalFlowReady;
    public bool IsNcnnRifeInstalled => false;
    public bool IsReadyForTensorRt => IsReadyForDirectMlRife;
    public bool IsReadyForNvof => IsReadyForOpticalFlow;
}

/// <summary>
/// Manages RIFE ONNX model resolution and configuration for the zero-copy GPU presenter.
/// VapourSynth and embedded Python are no longer used.
/// </summary>
public sealed class RifeTensorRtEngine : IFrameInterpolationEngine
{
    private readonly ILogger? _logger;
    private string _customDirectory = string.Empty;

    public string Name => "DirectML RIFE & GPU Optical Flow";
    public bool IsAvailable => true;
    public bool Enabled { get; set; }
    public InterpolationLevel Level { get; set; } = InterpolationLevel.Off;

    public string Model { get; set; } = AiInterpolationModelCatalog.DefaultModelId;
    public string TargetMode { get; set; } = "2x";
    public bool UseFp16 { get; set; } = true;
    public int GpuDeviceId { get; set; } = 0;

    public RifeTensorRtEngine(ILogger? logger = null)
    {
        _logger = logger;
    }

    public void SetCustomDirectory(string dir) => _customDirectory = dir ?? string.Empty;

    public string GetPrimaryRuntimeDirectory()
    {
        if (!string.IsNullOrWhiteSpace(_customDirectory) && Directory.Exists(_customDirectory))
            return _customDirectory;

        var env = Environment.GetEnvironmentVariable("QPLAYER_RIFE_DIR");
        if (!string.IsNullOrWhiteSpace(env) && Directory.Exists(env))
            return env;

        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return Path.Combine(localAppData, "Qplayer", "runtimes", "rife");
    }

    public string? ResolveActiveOnnxModelPath()
    {
        var path = AiInterpolationModelCatalog.ResolveModelPath(GetPrimaryRuntimeDirectory(), Model);
        if (path != null)
            _logger?.LogDebug("Resolved RIFE ONNX model for {Model}: {Path}", Model, path);
        return path;
    }

    public RifeEngineStatus GetStatus()
    {
        var runtimeDir = GetPrimaryRuntimeDirectory();
        var resolvedPath = AiInterpolationModelCatalog.ResolveModelPath(runtimeDir, Model);
        var hasModel = resolvedPath is not null;

        return new RifeEngineStatus
        {
            RuntimeDirectory = runtimeDir,
            IsDirectMlReady = true,
            IsOpticalFlowReady = true,
            HasModelWeights = hasModel,
            ResolvedModelPath = resolvedPath,
            ActiveModelName = AiInterpolationModelCatalog.GetSpec(Model).Id
        };
    }

    public bool CheckAvailability() => true;

    public bool CheckAvailability(InterpolationLevel level)
    {
        if (level == InterpolationLevel.TensorRtRife)
            return GetStatus().IsReadyForDirectMlRife;
        return true;
    }
}
