namespace QQPlayer.Core.Services;

/// <summary>Extracts a representative frame from a video into an image file.</summary>
public interface IThumbnailExtractor
{
    /// <summary>
    /// Extracts one frame from <paramref name="videoPath"/> into <paramref name="outputPath"/>
    /// (png/jpg by extension). Returns false when extraction fails.
    /// </summary>
    bool ExtractThumbnail(string videoPath, string outputPath, TimeSpan? at = null);
}
