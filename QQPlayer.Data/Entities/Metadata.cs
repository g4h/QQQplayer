namespace QQPlayer.Data.Entities;

/// <summary>Optional enhanced metadata (TMDB is a P4 item; schema reserved from v1).</summary>
public class Metadata
{
    public int Id { get; set; }
    public int MediaId { get; set; }
    public string? Title { get; set; }
    public int? Year { get; set; }
    public string? PosterUrl { get; set; }
    public string? Overview { get; set; }
    public string? Source { get; set; }
    public DateTime UpdatedAt { get; set; }

    public MediaFile Media { get; set; } = null!;
}
