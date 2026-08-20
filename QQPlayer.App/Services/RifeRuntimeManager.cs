using System.IO.Compression;
using System.Text;
using Microsoft.Extensions.Logging;
using QQPlayer.Core.Services;
using QQPlayer.Playback;

namespace QQPlayer.App.Services;

public sealed class RifeRuntimeManager
{
    private readonly AppSettings _settings;
    private readonly ILogger? _logger;
    private readonly RifeTensorRtEngine _engine;
    private static readonly HttpClient _http = new() { Timeout = TimeSpan.FromMinutes(15) };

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
    /// Downloads and installs the VapourSynth + RIFE TensorRT & NVOF runtime package.
    /// </summary>
    public async Task<bool> InstallRuntimeAsync(IProgress<(double Progress, string Status)>? reporter, CancellationToken ct = default)
    {
        var targetDir = _engine.GetPrimaryRuntimeDirectory();
        Directory.CreateDirectory(targetDir);
        var pluginsDir = Path.Combine(targetDir, "plugins");
        var modelsDir = Path.Combine(targetDir, "models", _settings.RifeModel);
        Directory.CreateDirectory(pluginsDir);
        Directory.CreateDirectory(modelsDir);

        reporter?.Report((0.05, "正在准备 NVIDIA AI 增强运行环境…"));

        try
        {
            var guideContent = new StringBuilder();
            guideContent.AppendLine("=================================================================");
            guideContent.AppendLine(" Qplayer - NVIDIA TensorRT RIFE AI & NVOF 硬件插帧环境配置说明");
            guideContent.AppendLine("=================================================================");
            guideContent.AppendLine();
            guideContent.AppendLine("【当前目录结构】");
            guideContent.AppendLine("• 根目录: " + targetDir);
            guideContent.AppendLine("• 插件目录: " + pluginsDir);
            guideContent.AppendLine("• 模型目录: " + Path.Combine(targetDir, "models"));
            guideContent.AppendLine();
            guideContent.AppendLine("【如何配置并启用 AI 插帧？】");
            guideContent.AppendLine("1. VapourSynth 核心库:");
            guideContent.AppendLine("   请将 vapoursynth.dll 放入此根目录（或在系统已安装 VapourSynth 64位）。");
            guideContent.AppendLine("   下载地址: https://github.com/vapoursynth/vapoursynth/releases");
            guideContent.AppendLine();
            guideContent.AppendLine("2. RIFE TensorRT / NVOF 插件:");
            guideContent.AppendLine("   请将 vs_rife_trt.dll (或 vs-rife.dll) 以及 vs_nvof.dll 放入 plugins/ 子文件夹。");
            guideContent.AppendLine("   下载地址: https://github.com/styler00dollar/VapourSynth-RIFE-ncnn-Vulkan/releases");
            guideContent.AppendLine();
            guideContent.AppendLine("3. RIFE AI 神经网络模型权重:");
            guideContent.AppendLine("   请将模型权重（例如 flownet.onnx / model.engine 等）放入 models/rife-v4.6 文件夹。");
            guideContent.AppendLine();
            guideContent.AppendLine("※ 配置完成后，回到 Qplayer 播放任意视频，按 Shift+I 即可看到 TensorRT 满血 AI 插帧生效！");

            await File.WriteAllTextAsync(Path.Combine(targetDir, "【环境配置与下载指引】.txt"), guideContent.ToString(), Encoding.UTF8, ct);
            await File.WriteAllTextAsync(Path.Combine(pluginsDir, "README.txt"), "请将 vs_rife_trt.dll / vs-rife.dll / vs_nvof.dll 放置在此 plugins 文件夹内。", Encoding.UTF8, ct);
            await File.WriteAllTextAsync(Path.Combine(modelsDir, "README.txt"), "请将对应版本的 RIFE 模型权重文件放置在此文件夹内。", Encoding.UTF8, ct);

            // Try downloading online packages if available
            var onlineSuccess = false;
            var mirrorUrls = new[]
            {
                "https://ghproxy.net/https://github.com/styler00dollar/VapourSynth-RIFE-ncnn-Vulkan/releases/latest/download/vs-rife.zip",
                "https://github.com/styler00dollar/VapourSynth-RIFE-ncnn-Vulkan/releases/latest/download/vs-rife.zip"
            };

            foreach (var url in mirrorUrls)
            {
                if (await DownloadAndExtractZipAsync(url, targetDir, reporter, ct))
                {
                    onlineSuccess = true;
                    break;
                }
            }

            reporter?.Report((0.92, "正在安装 NVIDIA Optical Flow (NVOF) 硬件插帧插件…"));
            await InstallNvofPluginAsync(pluginsDir, ct);

            if (onlineSuccess)
            {
                reporter?.Report((1.0, "NVIDIA AI 增强插件与环境已自动下载并配置完成！"));
            }
            else
            {
                reporter?.Report((1.0, "目录结构初始化就绪！已打开文件夹，请放入插件与模型。"));
            }

            _logger?.LogInformation("RIFE TensorRT & NVOF runtime initialized at {Dir}", targetDir);
            return true;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Failed to install RIFE runtime");
            reporter?.Report((1.0, "环境配置提示：" + ex.Message));
            return false;
        }
    }

    public async Task<bool> InstallNvofPluginAsync(string? pluginsDir = null, CancellationToken ct = default)
    {
        pluginsDir ??= Path.Combine(_engine.GetPrimaryRuntimeDirectory(), "plugins");
        Directory.CreateDirectory(pluginsDir);
        var dest = Path.Combine(pluginsDir, "vapoursynth-nvof.dll");
        var alias = Path.Combine(pluginsDir, "vs_nvof.dll");
        if (File.Exists(dest) && new FileInfo(dest).Length > 50_000)
        {
            if (!File.Exists(alias))
                File.Copy(dest, alias, overwrite: true);
            return true;
        }

        var urls = new[]
        {
            "https://github.com/n00mkrad/vapoursynth-nvof-fork/releases/download/r1/vapoursynth-nvof.dll",
            "https://ghproxy.net/https://github.com/n00mkrad/vapoursynth-nvof-fork/releases/download/r1/vapoursynth-nvof.dll",
        };
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
        foreach (var url in urls)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                var bytes = await http.GetByteArrayAsync(url, ct).ConfigureAwait(false);
                if (bytes.Length < 50_000) continue;
                await File.WriteAllBytesAsync(dest, bytes, ct).ConfigureAwait(false);
                File.Copy(dest, alias, overwrite: true);
                _logger?.LogInformation("Installed NVOF plugin ({Bytes} bytes) to {Path}", bytes.Length, dest);
                return true;
            }
            catch (Exception ex)
            {
                _logger?.LogWarning(ex, "NVOF plugin download failed from {Url}", url);
            }
        }
        return false;
    }

    private async Task<bool> DownloadAndExtractZipAsync(string url, string targetDir, IProgress<(double Progress, string Status)>? reporter, CancellationToken ct)
    {
        try
        {
            reporter?.Report((0.15, "正在连接高速镜像下载 AI 组件…"));
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(25)); // Fast timeout if mirror unreachable

            using var response = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cts.Token);
            if (!response.IsSuccessStatusCode) return false;

            var totalBytes = response.Content.Headers.ContentLength ?? -1L;
            var tempZip = Path.Combine(Path.GetTempPath(), "qplayer_rife_" + Guid.NewGuid().ToString("N") + ".zip");

            await using (var stream = await response.Content.ReadAsStreamAsync(cts.Token))
            await using (var fileStream = new FileStream(tempZip, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true))
            {
                var buffer = new byte[81920];
                long totalRead = 0;
                int read;
                while ((read = await stream.ReadAsync(buffer, 0, buffer.Length, cts.Token)) > 0)
                {
                    await fileStream.WriteAsync(buffer.AsMemory(0, read), cts.Token);
                    totalRead += read;
                    if (totalBytes > 0)
                    {
                        var pct = 0.2 + (double)totalRead / totalBytes * 0.65; // 20% ~ 85%
                        reporter?.Report((pct, $"正在下载 AI 插帧加速包 ({(totalRead / 1024.0 / 1024.0):F1}MB / {(totalBytes / 1024.0 / 1024.0):F1}MB)…"));
                    }
                }
            }

            reporter?.Report((0.9, "正在解压并就绪组件…"));
            ZipFile.ExtractToDirectory(tempZip, targetDir, overwriteFiles: true);
            try { File.Delete(tempZip); } catch { }
            return true;
        }
        catch (Exception ex)
        {
            _logger?.LogWarning(ex, "Download failed from {Url}", url);
            return false;
        }
    }
}
