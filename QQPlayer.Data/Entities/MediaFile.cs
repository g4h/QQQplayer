namespace QQPlayer.Data.Entities;

/// <summary>A single media file indexed in the library.</summary>
public class MediaFile
{
    public int Id { get; set; }
    public int LibraryId { get; set; }
    public int? LibraryFolderId { get; set; }
    public string Path { get; set; } = string.Empty;
    /// <summary>Case-insensitive canonical key used for Windows path identity.</summary>
    public string PathKey { get; set; } = string.Empty;
    public string Directory { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public string Ext { get; set; } = string.Empty;
    public long Size { get; set; }
    public double? Duration { get; set; }
    public int? Width { get; set; }
    public int? Height { get; set; }
    public string? VideoCodec { get; set; }
    public string? AudioCodec { get; set; }
    public DateTime AddedAt { get; set; }
    public DateTime? ModifiedAt { get; set; }

    public PlaybackHistory? History { get; set; }
    public Thumbnail? Thumbnail { get; set; }
    public Metadata? Metadata { get; set; }
    public LibraryFolder? LibraryFolder { get; set; }

    [System.ComponentModel.DataAnnotations.Schema.NotMapped]
    public string? ExternalId { get; set; }
}
