namespace QQPlayer.Data.Entities;

/// <summary>A sub-directory belonging to a library root (used for flat browse views).</summary>
public class MediaFolder
{
    public int Id { get; set; }
    public int LibraryId { get; set; }
    public string Path { get; set; } = string.Empty;

    public LibraryFolder Library { get; set; } = null!;
}
