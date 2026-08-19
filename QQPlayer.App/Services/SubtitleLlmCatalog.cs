namespace QQPlayer.App.Services;

public sealed record SubtitleLlmOption(
    string Id,
    string DisplayName,
    string FolderName,
    string Family,
    IReadOnlyList<string> FileHints,
    string HfRepo,
    string RemoteFile,
    int ApproxMb,
    string Sha256,
    long ExpectedBytes);

/// <summary>Built-in local GGUF models for English subtitle translation.</summary>
public static class SubtitleLlmCatalog
{
    public const string HyMt18 = "hy-mt2-1.8b";
    public const string HyMt7b = "hy-mt2-7b";
    public const string Qwen35_4b = "qwen3.5-4b";
    public const string DefaultModelId = HyMt18;

    public static readonly IReadOnlyList<SubtitleLlmOption> All = new[]
    {
        new SubtitleLlmOption(HyMt18, "Hy-MT2 1.8B", "Hy-MT2-1.8B-GGUF", "hymt",
            new[] { "hy-mt2-1.8", "hymt2-1.8", "hunyuan-mt-1.8", "hunyuan-mt2-1.8" },
            "tencent/Hy-MT2-1.8B-GGUF", "Hy-MT2-1.8B-Q4_K_M.gguf", 1081,
            "dc5f44fcf1fa496ee7ad725982c0c8c553a4de00259b53af84c4b89fb0c06699", 1133080448),
        new SubtitleLlmOption(HyMt7b, "Hy-MT2 7B", "Hy-MT2-7B-GGUF", "hymt",
            new[] { "hy-mt2-7b", "hymt2-7b", "hunyuan-mt-7b", "hunyuan-mt2-7b" },
            "tencent/Hy-MT2-7B-GGUF", "Hy-MT2-7B-Q4_K_M.gguf", 4410,
            "9f96256500f3fc1ab4d64336b58f52a949a95ad7516b0c229476eef782f9f77b", 4624648896),
        new SubtitleLlmOption(Qwen35_4b, "Qwen3.5 4B", "Qwen3.5-4b", "qwen",
            new[] { "qwen3.5-4b", "qwen3.5-4", "qwen-3.5-4b", "qwen3.5_4b" },
            "unsloth/Qwen3.5-4B-GGUF", "Qwen3.5-4B-Q4_K_M.gguf", 2614,
            "00fe7986ff5f6b463e62455821146049db6f9313603938a70800d1fb69ef11a4", 2740937888),
    };

    public static IReadOnlyList<string> GetDownloadUrls(SubtitleLlmOption option) =>
        new[]
        {
            $"https://huggingface.co/{option.HfRepo}/resolve/main/{option.RemoteFile}",
            $"https://hf-mirror.com/{option.HfRepo}/resolve/main/{option.RemoteFile}",
        };

    public static SubtitleLlmOption? Find(string? id) =>
        All.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
        ?? All.FirstOrDefault(x => x.Id == DefaultModelId);

    public static string GetModelsRoot()
    {
        var appData = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Qplayer", "models");
        return appData;
    }

    public static IEnumerable<string> EnumerateSearchRoots()
    {
        yield return GetModelsRoot();
        var local = Path.Combine(AppContext.BaseDirectory, "models");
        if (!string.Equals(local, GetModelsRoot(), StringComparison.OrdinalIgnoreCase))
            yield return local;
    }

    public static string? FindGguf(string modelId)
    {
        var option = Find(modelId);
        if (option is null) return null;

        var candidates = new List<string>();
        foreach (var root in EnumerateSearchRoots())
        {
            if (!Directory.Exists(root)) continue;

            var folder = Path.Combine(root, option.FolderName);
            if (Directory.Exists(folder))
                candidates.AddRange(SafeEnumerateGguf(folder));

            // Also accept the GGUF sitting directly in models\ or a close-named folder.
            foreach (var dir in SafeEnumerateDirs(root))
            {
                var name = Path.GetFileName(dir);
                if (option.FileHints.Any(h => name.Contains(h, StringComparison.OrdinalIgnoreCase)))
                    candidates.AddRange(SafeEnumerateGguf(dir));
            }

            candidates.AddRange(SafeEnumerateGguf(root).Where(f =>
                option.FileHints.Any(h => Path.GetFileName(f).Contains(h, StringComparison.OrdinalIgnoreCase))));
        }

        return PickPreferredGguf(candidates);
    }

    public static string ExpectedFolder(string modelId)
    {
        var option = Find(modelId);
        return Path.Combine(GetModelsRoot(), option?.FolderName ?? modelId);
    }

    private static string? PickPreferredGguf(List<string> files)
    {
        var distinct = files
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(f =>
            {
                var name = Path.GetFileName(f);
                return !name.Contains("mmproj", StringComparison.OrdinalIgnoreCase)
                       && !name.Contains("lora", StringComparison.OrdinalIgnoreCase);
            })
            .ToList();
        if (distinct.Count == 0) return null;

        int Rank(string path)
        {
            var n = Path.GetFileName(path).ToLowerInvariant();
            if (n.Contains("q4_k_m") || n.Contains("q4_k_s")) return 0;
            if (n.Contains("q5_k")) return 1;
            if (n.Contains("q4")) return 2;
            if (n.Contains("q6_k") || n.Contains("q8")) return 3;
            if (n.Contains("iq4") || n.Contains("iq3")) return 4;
            return 5;
        }

        return distinct
            .OrderBy(Rank)
            .ThenBy(f => new FileInfo(f).Length)
            .First();
    }

    private static IEnumerable<string> SafeEnumerateGguf(string dir)
    {
        try { return Directory.EnumerateFiles(dir, "*.gguf", SearchOption.TopDirectoryOnly); }
        catch { return Array.Empty<string>(); }
    }

    private static IEnumerable<string> SafeEnumerateDirs(string dir)
    {
        try { return Directory.EnumerateDirectories(dir); }
        catch { return Array.Empty<string>(); }
    }
}
