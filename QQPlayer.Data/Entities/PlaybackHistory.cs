namespace QQPlayer.Data.Entities;

/// <summary>Playback progress for one media file (one row per file, resume point).</summary>
public class PlaybackHistory
{
    public int Id { get; set; }
    public int MediaId { get; set; }
    public double Position { get; set; }
    public double Duration { get; set; }
    public DateTime LastPlayedAt { get; set; }
    public bool Completed { get; set; }

    public MediaFile Media { get; set; } = null!;
}
