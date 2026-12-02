using System.Runtime.InteropServices;
using System.Runtime.Intrinsics.X86;
using Microsoft.Extensions.Logging;

namespace QQPlayer.App.Services;

/// <summary>Checks native runtime prerequisites (VC++ Redistributable, CPU SIMD) and resolves matching native binaries.</summary>
internal static class NativeRuntimeCheck
{
    private static readonly string[] RequiredVcDlls =
    {
        "vcruntime140.dll",
        "vcruntime140_1.dll",
        "msvcp140.dll",
        "vcomp140.dll"
    };

    private static readonly string[] LlamaDependencies =
    {
        "ggml-base.dll",
        "ggml-cpu.dll",
        "ggml.dll"
    };

    public static void EnsureVcRedistInstalled(string featureName)
    {
        var missing = new List<string>();
        foreach (var dll in RequiredVcDlls)
        {
            if (NativeLibrary.TryLoad(dll, out var handle))
                NativeLibrary.Free(handle);
            else
                missing.Add(dll);
        }

        if (missing.Count > 0)
        {
            throw new InvalidOperationException(
                $"缺少 Visual C++ 2015-2022 运行库 (x64)（{string.Join(", ", missing)}），无法使用{featureName}。请安装 Microsoft VC++ Redistributable (x64) 后重试。");
        }
    }

    public static void EnsureWhisperCpuSupported()
    {
        if (!Avx2.IsSupported || !Fma.IsSupported)
        {
            throw new InvalidOperationException(
                "当前 CPU 不支持 AVX2/FMA 指令集，无法运行内置 Whisper 语音识别（不影响视频播放与字幕翻译）。");
        }
    }

    public static string? ResolveLlamaNativeDir(string baseDir)
    {
        string[] tiers = Avx2.IsSupported
            ? new[] { "avx2", "avx", "noavx" }
            : Avx.IsSupported
                ? new[] { "avx", "noavx" }
                : new[] { "noavx" };

        var nativeRoot = Path.Combine(baseDir, "runtimes", "win-x64", "native");
        foreach (var tier in tiers)
        {
            var candidate = Path.Combine(nativeRoot, tier);
            if (File.Exists(Path.Combine(candidate, "llama.dll")))
                return candidate;
        }

        return File.Exists(Path.Combine(baseDir, "llama.dll")) ? baseDir : null;
    }

    public static void PreloadLlamaDependencies(string nativeDir, ILogger? logger)
    {
        foreach (var dll in LlamaDependencies)
        {
            var fullPath = Path.Combine(nativeDir, dll);
            if (!File.Exists(fullPath)) continue;
            if (!NativeLibrary.TryLoad(fullPath, out _))
                logger?.LogWarning("Failed to pre-load native dependency {Path}", fullPath);
        }
    }
}
