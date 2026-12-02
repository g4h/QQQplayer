namespace QQPlayer.Data.Entities;

/// <summary>A directory hidden from the library browse UI (files stay on disk).</summary>
public class HiddenFolder
{
    public int Id { get; set; }
    public int LibraryId { get; set; }
    public string Path { get; set; } = string.Empty;
    public DateTime HiddenAt { get; set; }
}
