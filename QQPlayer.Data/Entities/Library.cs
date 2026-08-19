namespace QQPlayer.Data.Entities;

/// <summary>A named media library the user creates (e.g. "电影", "电视剧").</summary>
public class Library
{
    public int Id { get; set; }
    public string Name { get; set; } = string.Empty;
    public DateTime CreatedAt { get; set; }

    public bool ShowOnHome { get; set; } = true;

    public List<LibraryFolder> Folders { get; set; } = new();
}
