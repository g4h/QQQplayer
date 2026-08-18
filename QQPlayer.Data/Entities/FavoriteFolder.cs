namespace QQPlayer.Data.Entities;

/// <summary>A directory marked as favorite/bookmarked by the user.</summary>
public class FavoriteFolder
{
    public int Id { get; set; }
    public int LibraryId { get; set; }
    public string Path { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public DateTime FavoritedAt { get; set; }
}
