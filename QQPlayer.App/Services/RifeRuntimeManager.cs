using System.IO.Compression;
using Microsoft.Extensions.Logging;
using QQPlayer.Core.Services;
using QQPlayer.Playback;
using QQPlayer.Playback.Interpolation;

namespace QQPlayer.App.Services;

public sealed class RifeRuntimeManager
{
    private readonly AppSettings _settings;
    private readonly ILogger? _logger;
    private readonly RifeTensorRtEngine _engine;
    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(10) };

    public RifeRuntimeManager(AppSettings settings, ILogger? logger = null)
    {
        _settings = settings;
        _logger = logger;
        _engine = new RifeTensorRtEngine(logger);
        _engine.SetCustomDirectory(settings.RifeCustomDirectory);
        _engine.Model = settings.RifeModel;
        _engine.TargetMode = settings.RifeTargetMode;
        _engine.UseFp16 = settings.RifeFp16;
        _engine.GpuDeviceId = settings.RifeGpuId;
    }

    public RifeTensorRtEngine Engine => _engine;

    public RifeEngineStatus GetStatus()
    {
        var status = _engine.GetStatus();
        status.IsNvidiaGpuDetected = GpuInfo.HasNvidiaGpu();
        status.GpuName = GpuInfo.GetAdapterSummary();
        return status;
    }

    public void SyncFromSettings()
    {
        _engine.SetCustomDirectory(_settings.RifeCustomDirectory);
        _engine.Model = _settings.RifeModel;
        _engine.TargetMode = _settings.RifeTargetMode;
        _engine.UseFp16 = _settings.RifeFp16;
        _engine.GpuDeviceId = _settings.RifeGpuId;
    }

    /// <summary>
    /// Downloads only the lightweight DirectML-compatible RIFE ONNX model (~11-22 MB).
    /// No Python, no VapourSynth, and no external CUDA/TRT zip packages are required.
    /// </summary>
    public async Task<bool> InstallRuntimeAsync(IProgress<(double Progress, string Status)>? reporter, CancellationToken ct = default)
    {
        var runtimeDir = _engine.GetPrimaryRuntimeDirectory();
        var spec = AiInterpolationModelCatalog.GetSpec(_settings.RifeModel);
        var destPath = AiInterpolationModelCatalog.GetPreferredDownloadPath(runtimeDir, spec.Id);
        Directory.CreateDirectory(Path.GetDirectoryName(destPath)!);

        if (AiInterpolationModelCatalog.IsValidOnnxFile(destPath))
        {
            reporter?.Report((1.0, $"{spec.DisplayName} 模型已就绪，可直接开启 DirectML 零拷贝插帧！"));
            return true;
        }

        reporter?.Report((0.05, $"正在下载 {spec.DisplayName} (约 {spec.ApproxMb} MB)…"));

        foreach (var url in spec.DownloadUrls)
        {
            ct.ThrowIfCancellationRequested();
            if (await DownloadFileWithProgressAsync(url, destPath, spec.ApproxMb, reporter, ct))
            {
                if (AiInterpolationModelCatalog.IsValidOnnxFile(destPath))
                {
                    reporter?.Report((1.0, $"{spec.DisplayName} 下载完成，DirectML 零拷贝 AI 插帧已就绪！"));
                    _logger?.LogInformation("Downloaded RIFE ONNX model {Model} to {Path}", spec.Id, destPath);
                    return true;
                }
            }
        }

        reporter?.Report((1.0, $"模型下载失败，请检查网络或手动将 {spec.FileName} 放入 {Path.GetDirectoryName(destPath)}（仍可直接使用免模型的 GPU 极速光流插帧）。"));
        return false;
    }

    private async Task<bool> DownloadFileWithProgressAsync(
        string url,
        string destPath,
        int approxMb,
        IProgress<(double Progress, string Status)>? reporter,
        CancellationToken ct)
    {
        var tempPath = destPath + ".downloading";
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(45));

            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!response.IsSuccessStatusCode) return false;

            var totalBytes = response.Content.Headers.ContentLength ?? (approxMb * 1024L * 1024L);
            await using (var stream = await response.Content.ReadAsStreamAsync(cts.Token))
            await using (var file = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buffer = new byte[81920];
                long totalRead = 0;
                int read;
                while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, cts.Token)) > 0)
                {
                    await file.WriteAsync(buffer.AsMemory(0, read), cts.Token);
                    totalRead += read;
                    if (totalBytes > 0)
                    {
                        var pct = Math.Clamp(0.08 + (double)totalRead / totalBytes * 0.88, 0.08, 0.96);
                        reporter?.Report((pct, $"正在下载 RIFE ONNX 模型 ({totalRead / 1024.0 / 1024.0:F1} / {totalBytes / 1024.0 / 1024.0:F1} MB)…"));
                    }
                }
            }

            if (new FileInfo(tempPath).Length < 1_000_000)
            {
                try { File.Delete(tempPath); } catch { }
                return false;
            }

            File.Move(tempPath, destPath, overwrite: true);
            return true;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Model download failed from {Url}", url);
            try { if (File.Exists(tempPath)) File.Delete(tempPath); } catch { }
            return false;
        }
    }
}
