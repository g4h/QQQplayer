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
