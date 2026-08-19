namespace QQPlayer.Core.Services;

/// <summary>UI-facing library row: media file + resume fraction + thumbnail.</summary>
public sealed record LibraryItem(
    int MediaId,
    string Path,
    string FileName,
    string Title,
    string Ext,
    double? Duration,
    int? Width,
    int? Height,
    double ProgressFraction,
    bool Completed,
    string? ThumbnailPath,
    string Source = "local",
    string? ExternalId = null)
{
    /// <summary>Formatted duration "1:23:45".</summary>
    public string DurationText
    {
        get
        {
            if (Duration is not { } d || d <= 0) return string.Empty;
            var t = TimeSpan.FromSeconds(d);
            return t.TotalHours >= 1 ? $"{(int)t.TotalHours}:{t.Minutes:00}:{t.Seconds:00}" : $"{t.Minutes}:{t.Seconds:00}";
        }
    }
}

/// <summary>Summary information for a library on the home dashboard.</summary>
public sealed record LibrarySummary(
    int LibraryId,
    string LibraryName,
    int MediaCount,
    int FolderCount,
    double TotalDurationSeconds,
    List<LibraryItem> ContinueWatching,
    bool ShowOnHome = true);

/// <summary>Summary of a favorited folder for display in Favorites or Home.</summary>
public sealed record FavoriteFolderSummary(
    int Id,
    int LibraryId,
    string LibraryName,
    string Path,
    string Name,
    int MediaCount,
    DateTime FavoritedAt);

/// <summary>Detailed favorited folder with contained media items.</summary>
public sealed record FavoriteFolderDetail(
    int Id,
    int LibraryId,
    string LibraryName,
    string Path,
    string Name,
    int MediaCount,
    DateTime FavoritedAt,
    List<LibraryItem> Items);



