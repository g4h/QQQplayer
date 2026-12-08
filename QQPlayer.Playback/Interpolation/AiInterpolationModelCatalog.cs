namespace QQPlayer.Playback.Interpolation;

public sealed record AiInterpolationModelSpec(
    string Id,
    string DisplayName,
    string FileName,
    int ApproxMb,
    string Description,
    string[] DownloadUrls,
    string? Sha256 = null);

/// <summary>
/// Catalog and local resolver for DirectML-compatible RIFE ONNX models.
/// Replaces the legacy VapourSynth / Python plugin discovery.
/// </summary>
public static class AiInterpolationModelCatalog
{
    public const string DefaultModelId = "rife-v4.26";

    public static IReadOnlyList<AiInterpolationModelSpec> Models { get; } =
    [
        new(
            "rife-v4.26",
            "RIFE v4.26 (推荐·高画质)",
            "rife_v4.26.onnx",
            22,
            "细节与动态稳定性最佳，全 DX12 显卡 DirectML 零拷贝运行。",
            [
                "https://github.com/AmusementClub/vs-mlrt/releases/download/model-20250111/rife_v4.26.onnx",
                "https://ghproxy.net/https://github.com/AmusementClub/vs-mlrt/releases/download/model-20250111/rife_v4.26.onnx",
                "https://hf-mirror.com/datasets/kieran514/rife-onnx/resolve/main/rife_v4.26.onnx",
                "https://huggingface.co/datasets/kieran514/rife-onnx/resolve/main/rife_v4.26.onnx"
            ]),
        new(
            "rife-v4.25-lite",
            "RIFE v4.25 Lite (极速·低占用)",
            "rife_v4.25_lite.onnx",
            12,
            "计算量减半，适合 4K 高分或核显/轻薄本流畅插帧。",
            [
                "https://github.com/AmusementClub/vs-mlrt/releases/download/model-20250111/rife_v4.25_lite.onnx",
                "https://ghproxy.net/https://github.com/AmusementClub/vs-mlrt/releases/download/model-20250111/rife_v4.25_lite.onnx",
                "https://hf-mirror.com/datasets/kieran514/rife-onnx/resolve/main/rife_v4.25_lite.onnx"
            ]),
        new(
            "rife-v4.6",
            "RIFE v4.6 (经典均衡)",
            "rife_v4.6.onnx",
            11,
            "经典轻量模型，动漫与实拍表现稳定。",
            [
                "https://github.com/AmusementClub/vs-mlrt/releases/download/model-20250111/rife_v4.6.onnx",
                "https://ghproxy.net/https://github.com/AmusementClub/vs-mlrt/releases/download/model-20250111/rife_v4.6.onnx",
                "https://hf-mirror.com/datasets/kieran514/rife-onnx/resolve/main/rife_v4.6.onnx"
            ])
    ];

    public static AiInterpolationModelSpec GetSpec(string? modelId)
    {
        if (!string.IsNullOrWhiteSpace(modelId))
        {
            foreach (var m in Models)
            {
                if (string.Equals(m.Id, modelId.Trim(), StringComparison.OrdinalIgnoreCase))
                    return m;
            }
            if (modelId.Contains("4.25", StringComparison.OrdinalIgnoreCase))
                return Models[1];
            if (modelId.Contains("4.6", StringComparison.OrdinalIgnoreCase))
                return Models[2];
        }
        return Models[0];
    }

    /// <summary>
    /// Searches the local runtime directory for a usable ONNX file matching <paramref name="modelId"/>,
    /// falling back to any valid RIFE ONNX model found under models/.
    /// </summary>
    public static string? ResolveModelPath(string runtimeDir, string? modelId)
    {
        if (string.IsNullOrWhiteSpace(runtimeDir)) return null;
        var spec = GetSpec(modelId);
        var modelsRoot = Path.Combine(runtimeDir, "models");
        var pluginsModelsRoot = Path.Combine(runtimeDir, "plugins", "models");

        // 1. Exact preferred paths (prefers static 11-ch rife/ over dynamic rife_v2/ for DirectML speed)
        string[] exactCandidates =
        [
            Path.Combine(modelsRoot, "rife", spec.FileName),
            Path.Combine(modelsRoot, spec.Id, spec.FileName),
            Path.Combine(modelsRoot, spec.Id, "flownet.onnx"),
            Path.Combine(modelsRoot, spec.FileName),
            Path.Combine(pluginsModelsRoot, "rife", spec.FileName),
            Path.Combine(modelsRoot, "rife_v2", spec.FileName)
        ];

        foreach (var path in exactCandidates)
        {
            if (IsValidOnnxFile(path)) return path;
        }

        // 2. Scan for any matching version ONNX, or any valid RIFE ONNX under models/
        if (Directory.Exists(modelsRoot))
        {
            try
            {
                var allOnnx = Directory.EnumerateFiles(modelsRoot, "*.onnx", SearchOption.AllDirectories)
                    .Where(IsValidOnnxFile)
                    .OrderBy(p => p.Contains("rife_v2", StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                    .ToList();

                var verToken = spec.Id.Replace("rife-v", "", StringComparison.OrdinalIgnoreCase).Replace("-lite", "", StringComparison.OrdinalIgnoreCase);
                var matched = allOnnx.FirstOrDefault(p => Path.GetFileName(p).Contains(verToken, StringComparison.OrdinalIgnoreCase));
                if (matched != null) return matched;
                if (allOnnx.Count > 0) return allOnnx[0];
            }
            catch
            {
            }
        }

        return null;
    }

    public static string GetPreferredDownloadPath(string runtimeDir, string? modelId)
    {
        var spec = GetSpec(modelId);
        return Path.Combine(runtimeDir, "models", "rife", spec.FileName);
    }

    public static bool IsValidOnnxFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path)) return false;
        try
        {
            if (new FileInfo(path).Length <= 1_000_000) return false;
            using var fs = File.OpenRead(path);
            Span<byte> head = stackalloc byte[32];
            var read = fs.Read(head);
            if (read < 4) return false;
            var i = 0;
            while (i < read && head[i] is (byte)' ' or (byte)'\t' or (byte)'\r' or (byte)'\n')
                i++;
            if (i < read && head[i] is (byte)'<' or (byte)'{')
                return false;
            return true;
        }
        catch
        {
            return false;
        }
    }
}
