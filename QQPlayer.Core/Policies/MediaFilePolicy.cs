namespace QQPlayer.Core.Policies;

/// <summary>Extension whitelist and file rules shared by the scanner and the player.</summary>
public static class MediaFilePolicy
{
    /// <summary>Container extensions the library indexes and the player opens.</summary>
    public static readonly HashSet<string> SupportedExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".avi", ".ts", ".flv", ".m4v", ".mov", ".wmv", ".webm",
        ".mpg", ".mpeg", ".m2ts", ".mts", ".3gp", ".ogv", ".vob", ".rmvb", ".rm", ".asf",
        ".swf", ".iso", ".bdmv"
    };

    public static bool IsSupportedFile(string path) =>
        SupportedExtensions.Contains(System.IO.Path.GetExtension(path));

    public static bool IsSupportedExtension(string extension) =>
        SupportedExtensions.Contains(extension);
}
