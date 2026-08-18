namespace QQPlayer.Data.Entities;

/// <summary>A root folder added to a media library.</summary>
public class LibraryFolder
{
    public int Id { get; set; }
    public int LibraryId { get; set; }
    public string Path { get; set; } = string.Empty;
    public bool Recursive { get; set; } = true;
    public bool IsActive { get; set; } = true;
    public DateTime AddedAt { get; set; }

    public Library Library { get; set; } = null!;
    public List<MediaFolder> Folders { get; set; } = new();
    public List<MediaFile> MediaFiles { get; set; } = new();
}
