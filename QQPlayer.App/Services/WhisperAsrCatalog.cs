namespace QQPlayer.App.Services;

/// <summary>Local Whisper.cpp GGML models for English / Japanese speech-to-text.</summary>
public static class WhisperAsrCatalog
{
    public const string Small = "whisper-small";
    public const string Medium = "whisper-medium";
    public const string DefaultModelId = Small;

    public static readonly IReadOnlyList<SubtitleLlmOption> All = new[]
    {
        new SubtitleLlmOption(Small, "Whisper Small（约 466 MB，英/日）", "whisper-small", "whisper",
            new[] { "ggml-small.bin", "whisper-small" },
            "ggerganov/whisper.cpp", "ggml-small.bin", 466,
            "1be3a9b2063867b937e64e2ec7483364a79917e157fa98c5d94b5c1fffea987b", 487601967,
            Backend: "whisper-ggml"),
        new SubtitleLlmOption(Medium, "Whisper Medium（约 1.5 GB，英/日更准）", "whisper-medium", "whisper",
            new[] { "ggml-medium.bin", "whisper-medium" },
            "ggerganov/whisper.cpp", "ggml-medium.bin", 1463,
            "6c14d5adee5f86394037b4e4e8b59f1673b6cee10e3cf0b11bbdbee79c156208", 1533763059,
            Backend: "whisper-ggml"),
    };

    public static SubtitleLlmOption? Find(string? id) =>
        All.FirstOrDefault(x => x.Id.Equals(id, StringComparison.OrdinalIgnoreCase))
        ?? All.FirstOrDefault(x => x.Id == DefaultModelId);

    public static string GetModelsRoot() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Qplayer", "models");

    public static string ExpectedFolder(string modelId)
    {
        var option = Find(modelId);
        return Path.Combine(GetModelsRoot(), option?.FolderName ?? modelId);
    }

    public static string ExpectedFile(string modelId)
    {
        var option = Find(modelId);
        return Path.Combine(ExpectedFolder(modelId), option?.RemoteFile ?? "ggml-small.bin");
    }

    public static string? FindInstalled(string modelId)
    {
        var option = Find(modelId);
        if (option is null) return null;
        var dest = Path.Combine(ExpectedFolder(option.Id), option.RemoteFile);
        if (IsValidModelFile(dest, option))
            return dest;

        var root = GetModelsRoot();
        if (!Directory.Exists(root)) return null;

        string? found = null;
        try
        {
            foreach (var file in Directory.EnumerateFiles(root, option.RemoteFile, SearchOption.AllDirectories))
            {
                if (!IsValidModelFile(file, option)) continue;
                found = file;
                break;
            }
        }
        catch
        {
            return null;
        }

        if (found is null) return null;
        if (string.Equals(found, dest, StringComparison.OrdinalIgnoreCase))
            return dest;

        try
        {
            var destDir = Path.GetDirectoryName(dest);
            if (!string.IsNullOrEmpty(destDir))
                Directory.CreateDirectory(destDir);
            if (File.Exists(dest))
                File.Delete(dest);
            File.Move(found, dest);
            var okSrc = found + ".ok";
            var okDst = dest + ".ok";
            if (File.Exists(okSrc))
            {
                try { File.Move(okSrc, okDst, overwrite: true); } catch { }
            }
            return dest;
        }
        catch
        {
            return found;
        }
    }

    private static bool IsValidModelFile(string path, SubtitleLlmOption option)
    {
        try
        {
            if (!File.Exists(path)) return false;
            var length = new FileInfo(path).Length;
            if (length < 1024 * 1024) return false;
            return option.ExpectedBytes <= 0 || length == option.ExpectedBytes;
        }
        catch
        {
            return false;
        }
    }
}
