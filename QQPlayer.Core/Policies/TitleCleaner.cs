using System.Text.RegularExpressions;

namespace QQPlayer.Core.Policies;

/// <summary>Turns raw file names into human-friendly titles.</summary>
public static partial class TitleCleaner
{
    // Release tags commonly appended to scene/release names.
    private static readonly string[] ReleaseTags =
    {
        "2160p", "1080p", "720p", "480p", "4k", "uhd", "hdr10", "hdr10+", "dolby vision", "dv",
        "hevc", "h265", "x265", "av1", "vp9", "h264", "x264", "avc", "bluray", "blu-ray", "bdrip",
        "web-dl", "webdl", "webrip", "web-rip", "hdtv", "hdrip", "dvdrip", "remux", "proper",
        "repack", "extended", "unrated", "imax", "remastered", "multisub", "multi-audio",
        "10bit", "8bit", "hq", "opus", "aac", "flac", "dts", "dd5.1", "5.1", "7.1", "atmos",
        "truehd", "ac3", "xvid", "divx", "h.265", "h.264"
    };

    public static string Clean(string fileName)
    {
        var raw = System.IO.Path.GetFileNameWithoutExtension(fileName);
        if (string.IsNullOrWhiteSpace(raw)) return fileName;

        var name = raw.Trim();
        var isReleaseStyle = HasReleaseMarker(name);

        // Strip release tags while the original separators (".-") are still intact
        // (tags like "WEB-DL" / "h.264" only match in that form).
        name = TagsRegex.Replace(name, " ");

        // Scene release group suffix: "Name.2020.1080p.x264-GROUP" → strip "-GROUP"
        // (only when the name already carries release markers, to avoid eating real words).
        if (isReleaseStyle)
        {
            name = TrailingGroupRegex().Replace(name, " ");
        }

        // Normalize separators: dots and underscores to spaces.
        name = SeparatorsRegex().Replace(name, " ");

        // Cut off year, then episode markers.
        name = YearSuffixRegex().Replace(name, " ");

        // Episode markers: "S01E05" / "E05".
        var episode = SeasonEpisodeRegex().Match(name);
        if (episode.Success)
        {
            var hasSeason = episode.Groups["s"].Success;
            var season = hasSeason ? int.Parse(episode.Groups["s"].Value) : 0;
            var ep = int.Parse(episode.Groups["e"].Value);
            name = EpisodeRegex().Replace(name, " ");
            name = hasSeason
                ? $"{name.Trim()} (S{season:00}E{ep:00})"
                : $"{name.Trim()} (E{ep:00})";
        }

        name = CollapseSpacesRegex().Replace(name, " ").Trim();
        return name.Trim(' ', '-', '_', '.');
    }

    /// <summary>Extracts season/episode numbers, e.g. "show.s01e02.mkv" → (1, 2).</summary>
    public static (int Season, int Episode)? ParseSeasonEpisode(string fileName)
    {
        var m = SeasonEpisodeRegex().Match(System.IO.Path.GetFileNameWithoutExtension(fileName));
        if (!m.Success) return null;
        var season = m.Groups["s"].Success ? int.Parse(m.Groups["s"].Value) : 0;
        var episode = int.Parse(m.Groups["e"].Value);
        return (season, episode);
    }

    private static bool HasReleaseMarker(string name) =>
        YearSuffixRegex().IsMatch(name) || ResolutionTagRegex().IsMatch(name);

    [GeneratedRegex(@"[._\-]+", RegexOptions.Compiled)]
    private static partial Regex SeparatorsRegex();

    [GeneratedRegex(@"\b(19|20)\d{2}\b", RegexOptions.Compiled)]
    private static partial Regex YearSuffixRegex();

    [GeneratedRegex(@"\b(2160p|1080p|720p|480p|4k|uhd|hdr|bluray|web-?dl|webrip|bdrip|hdrip|dvdrip|remux)\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex ResolutionTagRegex();

    // Season/episode with named groups; alternatives share group names (allowed in .NET).
    [GeneratedRegex(@"\b(?:s(?<s>\d{1,2})e(?<e>\d{1,3})|e(?<e>\d{1,3})|s(?<s>\d{1,2}))\b", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex SeasonEpisodeRegex();

    [GeneratedRegex(@"(?:s\d{1,2}e\d{1,3}|e\d{1,3}|s\d{1,2})", RegexOptions.IgnoreCase | RegexOptions.Compiled)]
    private static partial Regex EpisodeRegex();

    // Release group: trailing "-XXX" / "_XXX" (2-6 alnum).
    [GeneratedRegex(@"[-_][A-Za-z0-9]{2,6}$", RegexOptions.Compiled)]
    private static partial Regex TrailingGroupRegex();

    [GeneratedRegex(@"\s{2,}", RegexOptions.Compiled)]
    private static partial Regex CollapseSpacesRegex();

    // Built from the tag list at runtime (attribute arguments must be constants).
    private static readonly Regex TagsRegex =
        new(@"\b(?:" + string.Join("|", ReleaseTags.Select(Regex.Escape)) + @")\b",
            RegexOptions.IgnoreCase | RegexOptions.Compiled);
}
