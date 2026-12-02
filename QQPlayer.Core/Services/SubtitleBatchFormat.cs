using System.Text;
using System.Text.RegularExpressions;

namespace QQPlayer.Core.Services;

/// <summary>Numbered multi-cue prompt / parse for one LLM translation call.</summary>
public static class SubtitleBatchFormat
{
    /// <summary>Max cues in one LLM numbered batch (prefetch only).</summary>
    public const int MaxLines = 8;

    /// <summary>Opus-MT prefetch group. Sequential, no numbered prompt.</summary>
    public const int OpusPrefetchLines = 4;

    /// <summary>How far ahead of playback to collect cues for prefetch.</summary>
    public const double PrefetchHorizonSeconds = 72;

    /// <summary>Hard cap on collected upcoming cues in the prefetch window.</summary>
    public const int PrefetchMaxCues = 24;

    private static readonly Regex Numbered = new(
        @"^\s*(?:\[)?(\d{1,2})(?:[\.\)\]、:：]|\s)+(.+)$",
        RegexOptions.Compiled);

    public static string NumberedSource(IReadOnlyList<string> lines)
    {
        var sb = new StringBuilder();
        for (var i = 0; i < lines.Count; i++)
        {
            if (i > 0) sb.Append('\n');
            sb.Append(i + 1).Append(". ").Append(SubtitleText.FlattenLine(lines[i]));
        }
        return sb.ToString();
    }

    public static string[] ParseTranslations(string raw, int count)
    {
        var result = new string[Math.Max(0, count)];
        if (string.IsNullOrWhiteSpace(raw) || count <= 0)
            return result;

        var mapped = 0;
        var fallback = new List<string>(count);
        foreach (var rawLine in raw.Replace("\r\n", "\n").Replace('\r', '\n')
                     .Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var line = TrimDecor(rawLine);
            if (line.Length == 0) continue;

            var m = Numbered.Match(line);
            if (m.Success
                && int.TryParse(m.Groups[1].Value, out var n)
                && n >= 1 && n <= count)
            {
                var text = SubtitleText.SanitizeTranslation(TrimDecor(m.Groups[2].Value));
                if (SubtitleText.LooksLikeChinese(text))
                {
                    if (result[n - 1] is null) mapped++;
                    result[n - 1] = text;
                    continue;
                }
            }

            var fallbackLine = SubtitleText.SanitizeTranslation(line);
            if (SubtitleText.LooksLikeChinese(fallbackLine))
                fallback.Add(fallbackLine);
        }

        if (mapped == 0 && fallback.Count > 0)
        {
            var n = Math.Min(count, fallback.Count);
            for (var i = 0; i < n; i++)
                result[i] = fallback[i];
        }

        return result;
    }

    /// <summary>
    /// While the model is still generating, only keep lines that are already followed by the next number
    /// (or anything after a trailing newline). The last open line is treated as incomplete.
    /// </summary>
    public static string[] ParseStableTranslations(string raw, int count, bool finalized)
    {
        var parsed = ParseTranslations(raw, count);
        if (finalized || parsed.Length == 0)
            return parsed;

        var last = -1;
        for (var i = 0; i < parsed.Length; i++)
        {
            if (!string.IsNullOrEmpty(parsed[i]))
                last = i;
        }
        if (last < 0)
            return parsed;

        var nextNum = last + 2;
        var nextStarted = Regex.IsMatch(
            raw.Replace('\r', '\n'),
            @"(?:^|\n)\s*" + nextNum + @"\s*[\.\)\]、:：]",
            RegexOptions.Multiline);
        if (!nextStarted)
            parsed[last] = null!;
        return parsed;
    }

    private static string TrimDecor(string s)
        => s.Trim().Trim('"', '\'', '“', '”', '「', '」', '【', '】');
}
