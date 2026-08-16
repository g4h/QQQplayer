namespace QQPlayer.Data.Entities;

/// <summary>Cached thumbnail (extracted frame or downloaded poster) for a media file.</summary>
public class Thumbnail
{
    public int Id { get; set; }
    public int MediaId { get; set; }
    public string Path { get; set; } = string.Empty;

    /// <summary>How the thumbnail was produced: "frame" (抽帧) or "poster" (TMDB 封面).</summary>
    public string Source { get; set; } = "frame";
    public DateTime CreatedAt { get; set; }

    public MediaFile Media { get; set; } = null!;
}
