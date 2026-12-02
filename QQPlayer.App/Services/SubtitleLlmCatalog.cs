namespace QQPlayer.App.Services;

public sealed record SubtitleModelFile(
    string RemotePath,
    string LocalName,
    string Sha256,
    long ExpectedBytes);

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
    long ExpectedBytes,
    string Backend = "gguf",
    string? ModelScopeRepo = null,
    IReadOnlyList<SubtitleModelFile>? ExtraFiles = null)
{
    public bool IsGguf => Backend == "gguf";

    public IReadOnlyList<SubtitleModelFile> Files => ExtraFiles is { Count: > 0 }
        ? ExtraFiles
        : new[] { new SubtitleModelFile(RemoteFile, RemoteFile, Sha256, ExpectedBytes) };
}

/// <summary>Built-in local models for English subtitle translation.</summary>
public static class SubtitleLlmCatalog
{
    public const string HyMt18 = "hy-mt2-1.8b";
    public const string HyMt18_200 = "hy-mt2-1.8b-2bit";
    public const string HyMt18_125 = "hy-mt2-1.8b-1.25bit";
    public const string HyMt7b = "hy-mt2-7b";
    public const string OpusMtEnZh = "opus-mt-en-zh-ct2";
    public const string Qwen35_4b = "qwen3.5-4b";
    public const string DefaultModelId = HyMt18;

    public static readonly IReadOnlyList<SubtitleLlmOption> All = new[]
    {
        new SubtitleLlmOption(HyMt18, "Hy-MT2 1.8B", "Hy-MT2-1.8B-GGUF", "hymt",
            new[] { "hy-mt2-1.8", "hymt2-1.8", "hunyuan-mt-1.8", "hunyuan-mt2-1.8" },
            "tencent/Hy-MT2-1.8B-GGUF", "Hy-MT2-1.8B-Q4_K_M.gguf", 1081,
            "dc5f44fcf1fa496ee7ad725982c0c8c553a4de00259b53af84c4b89fb0c06699", 1133080448,
            ModelScopeRepo: "Tencent-Hunyuan/Hy-MT2-1.8B-GGUF"),
        // AngelSlim 2bit GGUF uses ggml type 40, which stock llama.cpp / LLamaSharp cannot load.
        new SubtitleLlmOption(HyMt18_200, "Hy-MT2 1.8B (2bit)", "Hy-MT2-1.8B-2Bit-GGUF", "hymt",
            new[] { "2bit", "2-bit", "2bit.gguf" },
            "tencent/Hy-MT2-1.8B-2Bit-GGUF", "Hy-MT2-1.8B-2Bit.gguf", 580,
            "", 0,
            ModelScopeRepo: "Tencent-Hunyuan/Hy-MT2-1.8B-2bit-GGUF"),
        // AngelSlim 1.25bit GGUF uses ggml type 42 (2bit-stride16). Same loader limitation as 2bit.
        new SubtitleLlmOption(HyMt18_125, "Hy-MT2 1.8B (1.25bit)", "Hy-MT2-1.8B-1.25bit-GGUF", "hymt",
            new[] { "1.25bit", "1.25-bit", "1.25bit.gguf" },
            "tencent/Hy-MT2-1.8B-1.25bit-GGUF", "Hy-MT2-1.8B-1.25Bit.gguf", 440,
            "cc497fe8f033b52b3b8b00a7669e9661435432f9d4cd43f7ed24400c01507a93", 461860800,
            ModelScopeRepo: "Tencent-Hunyuan/Hy-MT2-1.8B-1.25bit-GGUF"),
        new SubtitleLlmOption(HyMt7b, "Hy-MT2 7B", "Hy-MT2-7B-GGUF", "hymt",
            new[] { "hy-mt2-7b", "hymt2-7b", "hunyuan-mt-7b", "hunyuan-mt2-7b" },
            "tencent/Hy-MT2-7B-GGUF", "Hy-MT2-7B-Q4_K_M.gguf", 4410,
            "9f96256500f3fc1ab4d64336b58f52a949a95ad7516b0c229476eef782f9f77b", 4624648896),
        new SubtitleLlmOption(OpusMtEnZh, "Opus-MT en-zh CTranslate2 INT8_FLOAT16", "opus-mt-en-zh-ct2", "opus-mt",
            new[] { "opus-mt-en-zh", "opus-mt-enzh", "opus_mt_en_zh" },
            "Xenova/opus-mt-en-zh", "encoder_model_quantized.onnx", 117,
            "d3b7912bf6a9bd27e4c074c2df91d4ff3d5b4bc5f7f6c8d7cc9c805c98fbafee", 114352879,
            Backend: "opus-mt",
            ModelScopeRepo: "Xenova/opus-mt-en-zh",
            ExtraFiles: new[]
            {
                new SubtitleModelFile("onnx/encoder_model_quantized.onnx", "encoder_model_quantized.onnx",
                    "d3b7912bf6a9bd27e4c074c2df91d4ff3d5b4bc5f7f6c8d7cc9c805c98fbafee", 52899742),
                new SubtitleModelFile("onnx/decoder_model_quantized.onnx", "decoder_model_quantized.onnx",
                    "2c66a3981099b40edbb3a0d65e015d05964d42fecb9780f8422776eff5939112", 59842102),
                new SubtitleModelFile("source.spm", "source.spm",
                    "5775ddc9e3ff2fae91554da56468ad35ff56edaba870fea74447bc7234bfdaa8", 806435),
                new SubtitleModelFile("target.spm", "target.spm",
                    "81dc94efa84e4025ef38d25d5d07429fe41e3eb29d44003f1db6fe98487b0052", 804600),
                new SubtitleModelFile("vocab.json", "vocab.json",
                    "22c957348eed495ee925afc40a36da3e387c8a34a734c8486967c2dca271613e", 1747795),
            }),
        new SubtitleLlmOption(Qwen35_4b, "Qwen3.5 4B", "Qwen3.5-4b", "qwen",
            new[] { "qwen3.5-4b", "qwen3.5-4", "qwen-3.5-4b", "qwen3.5_4b" },
            "unsloth/Qwen3.5-4B-GGUF", "Qwen3.5-4B-Q4_K_M.gguf", 2614,
            "00fe7986ff5f6b463e62455821146049db6f9313603938a70800d1fb69ef11a4", 2740937888),
    };

    public static IReadOnlyList<string> GetDownloadUrls(SubtitleLlmOption option) =>
        GetDownloadUrls(option, option.RemoteFile);

    public static IReadOnlyList<string> GetDownloadUrls(SubtitleLlmOption option, string remotePath)
    {
        var urls = new List<string>
        {
            $"https://huggingface.co/{option.HfRepo}/resolve/main/{remotePath}",
            $"https://hf-mirror.com/{option.HfRepo}/resolve/main/{remotePath}",
        };
        if (!string.IsNullOrWhiteSpace(option.ModelScopeRepo))
            urls.Add($"https://www.modelscope.cn/models/{option.ModelScopeRepo}/resolve/master/{remotePath}");
        return urls;
    }

    public static SubtitleLlmOption? Find(string? id) =>
        All.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
        ?? All.FirstOrDefault(x => x.Id == DefaultModelId);

    /// <summary>
    /// Tencent 2bit (ggml type 40) and 1.25bit (type 42 / 2bit-stride16) GGUFs are AngelSlim
    /// formats that stock llama.cpp / LLamaSharp cannot load. Use official Q4_K_M 1.8B instead.
    /// </summary>
    public static bool RequiresOfficialQuantFallback(string? id) =>
        id is HyMt18_125 or HyMt18_200;

    public static SubtitleLlmOption ResolveRuntime(SubtitleLlmOption option) =>
        RequiresOfficialQuantFallback(option.Id) ? (Find(HyMt18) ?? option) : option;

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

    public static string ExpectedFolder(string modelId)
    {
        var option = Find(modelId);
        return Path.Combine(GetModelsRoot(), option?.FolderName ?? modelId);
    }

    public static string? FindInstalled(string modelId)
    {
        var option = Find(modelId);
        if (option is null) return null;
        option = ResolveRuntime(option);
        return option.IsGguf ? FindGguf(option.Id) : FindOpusFolder(option);
    }

    public static string? FindGguf(string modelId)
    {
        var option = Find(modelId);
        if (option is null || !option.IsGguf) return null;

        var candidates = new List<string>();
        foreach (var root in EnumerateSearchRoots())
        {
            if (!Directory.Exists(root)) continue;

            var folder = Path.Combine(root, option.FolderName);
            if (Directory.Exists(folder))
                candidates.AddRange(SafeEnumerateGguf(folder));

            foreach (var dir in SafeEnumerateDirs(root))
            {
                var name = Path.GetFileName(dir);
                if (!FolderMatches(option, name)) continue;
                candidates.AddRange(SafeEnumerateGguf(dir));
            }

            candidates.AddRange(SafeEnumerateGguf(root).Where(f => FileMatches(option, Path.GetFileName(f))));
        }

        return PickPreferredGguf(option, candidates);
    }

    private static string? FindOpusFolder(SubtitleLlmOption option)
    {
        foreach (var root in EnumerateSearchRoots())
        {
            var folder = Path.Combine(root, option.FolderName);
            if (OpusFolderComplete(option, folder))
                return folder;
        }

        return null;
    }

    public static bool OpusFolderComplete(SubtitleLlmOption option, string folder)
    {
        if (!Directory.Exists(folder)) return false;
        foreach (var file in option.Files)
        {
            var path = Path.Combine(folder, file.LocalName);
            if (!File.Exists(path)) return false;
            if (file.ExpectedBytes > 0)
            {
                try
                {
                    if (new FileInfo(path).Length < Math.Max(256, file.ExpectedBytes / 2))
                        return false;
                }
                catch { return false; }
            }
        }
        return true;
    }

    private static bool FolderMatches(SubtitleLlmOption option, string name)
    {
        if (option.Id == HyMt18 && (name.Contains("1.25", StringComparison.OrdinalIgnoreCase) || name.Contains("2bit", StringComparison.OrdinalIgnoreCase) || name.Contains("2-bit", StringComparison.OrdinalIgnoreCase)))
            return false;
        if (option.Id == HyMt18_125 && !name.Contains("1.25", StringComparison.OrdinalIgnoreCase))
            return false;
        if (option.Id == HyMt18_200 && !(name.Contains("2bit", StringComparison.OrdinalIgnoreCase) || name.Contains("2-bit", StringComparison.OrdinalIgnoreCase)))
            return false;
        return option.FileHints.Any(h => name.Contains(h, StringComparison.OrdinalIgnoreCase));
    }

    private static bool FileMatches(SubtitleLlmOption option, string name)
    {
        if (option.Id == HyMt18 && (name.Contains("1.25", StringComparison.OrdinalIgnoreCase) || name.Contains("2bit", StringComparison.OrdinalIgnoreCase) || name.Contains("2-bit", StringComparison.OrdinalIgnoreCase)))
            return false;
        if (option.Id == HyMt18_125)
            return name.Contains("1.25", StringComparison.OrdinalIgnoreCase);
        if (option.Id == HyMt18_200)
            return name.Contains("2bit", StringComparison.OrdinalIgnoreCase) || name.Contains("2-bit", StringComparison.OrdinalIgnoreCase);
        return option.FileHints.Any(h => name.Contains(h, StringComparison.OrdinalIgnoreCase));
    }

    private static string? PickPreferredGguf(SubtitleLlmOption option, List<string> files)
    {
        var distinct = files
            .Where(File.Exists)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Where(f =>
            {
                var name = Path.GetFileName(f);
                return !name.Contains("mmproj", StringComparison.OrdinalIgnoreCase)
                       && !name.Contains("lora", StringComparison.OrdinalIgnoreCase)
                       && FileMatches(option, name);
            })
            .ToList();
        if (distinct.Count == 0) return null;

        var exact = distinct.FirstOrDefault(f =>
            Path.GetFileName(f).Equals(option.RemoteFile, StringComparison.OrdinalIgnoreCase));
        if (exact is not null) return exact;

        int Rank(string path)
        {
            var n = Path.GetFileName(path).ToLowerInvariant();
            if (option.Id == HyMt18_125)
                return n.Contains("1.25") ? 0 : 8;
            if (option.Id == HyMt18_200)
                return n.Contains("2bit") || n.Contains("2-bit") ? 0 : 8;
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
