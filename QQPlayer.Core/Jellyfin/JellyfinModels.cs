using System.Text.Json.Serialization;

namespace QQPlayer.Core.Jellyfin;

public sealed class JellyfinAuthResponse
{
    public string? AccessToken { get; set; }
    public JellyfinUser? User { get; set; }
}

public sealed class JellyfinUser
{
    public string? Id { get; set; }
    public string? Name { get; set; }
}

public sealed class JellyfinQueryResult
{
    public List<JellyfinItem> Items { get; set; } = new();
    public int TotalRecordCount { get; set; }
}

public sealed class JellyfinItem
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public bool IsFolder { get; set; }
    public long? RunTimeTicks { get; set; }
    public string? MediaType { get; set; }
    public JellyfinUserData? UserData { get; set; }
    public List<JellyfinMediaSource>? MediaSources { get; set; }

    public double? DurationSeconds =>
        RunTimeTicks is > 0 ? RunTimeTicks.Value / 10_000_000.0 : null;

    public bool IsPlayable =>
        !IsFolder && Type is "Movie" or "Episode" or "Video" or "MusicVideo" or "TvChannel";
}

public sealed class JellyfinUserData
{
    public long PlaybackPositionTicks { get; set; }
    public bool Played { get; set; }
    public double? PlayedPercentage { get; set; }
    public int? UnplayedItemCount { get; set; }

    public bool IsItemWatched => Played || PlayedPercentage is >= 99.5;

    public bool IsFolderWatched => Played || UnplayedItemCount is 0;
}

public sealed class JellyfinMediaSource
{
    public string? Id { get; set; }
    public string? Path { get; set; }
    public string? Container { get; set; }
}

public sealed class JellyfinPublicSystem
{
    public string? ServerName { get; set; }
    public string? Id { get; set; }
    public string? Version { get; set; }
}

public sealed record JellyfinView(string Id, string Name, string CollectionType);
