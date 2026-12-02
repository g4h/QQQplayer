using System.Globalization;
using System.Text.RegularExpressions;

namespace QQPlayer.Core.Services;

public readonly record struct SubtitleCue(double Start, double End, string Text);

/// <summary>Parses SRT / ASS / SSA / VTT and finds sidecar files next to a video.</summary>
public static class SubtitleCueParser
{
    private static readonly string[] SidecarExtensions = { ".srt", ".ass", ".ssa", ".vtt" };
    private static readonly Regex Timeline = new(
        @"(\d{1,2}):(\d{2}):(\d{2})[,.](\d{1,3})\s*-->\s*(\d{1,2}):(\d{2}):(\d{2})[,.](\d{1,3})",
        RegexOptions.Compiled);
    private static readonly Regex VttShort = new(
        @"(\d{1,2}):(\d{2})[,.](\d{1,3})\s*-->\s*(\d{1,2}):(\d{2})[,.](\d{1,3})",
        RegexOptions.Compiled);

    public static IReadOnlyList<SubtitleCue> ParseFile(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
            return Array.Empty<SubtitleCue>();
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch
        {
            return Array.Empty<SubtitleCue>();
        }
        return Parse(text, Path.GetExtension(path));
    }

    public static IReadOnlyList<SubtitleCue> Parse(string content, string? extension = null)
    {
        if (string.IsNullOrWhiteSpace(content))
            return Array.Empty<SubtitleCue>();

        var ext = (extension ?? "").Trim().ToLowerInvariant();
        if (ext is ".ass" or ".ssa" || content.Contains("[Events]", StringComparison.OrdinalIgnoreCase))
            return ParseAss(content);
        if (ext is ".vtt" || content.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase))
            return ParseTimedBlocks(content, vtt: true);
        return ParseTimedBlocks(content, vtt: false);
    }

    public static string? FindBestSidecar(string mediaPath, string? preferredFile = null)
    {
        if (!string.IsNullOrWhiteSpace(preferredFile) && File.Exists(preferredFile))
            return preferredFile;
        if (string.IsNullOrWhiteSpace(mediaPath))
            return null;

        var dir = Path.GetDirectoryName(mediaPath);
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir))
            return null;

        var stem = Path.GetFileNameWithoutExtension(mediaPath);
        List<string> candidates;
        try
        {
            candidates = Directory.EnumerateFiles(dir)
                .Where(p => SidecarExtensions.Contains(Path.GetExtension(p), StringComparer.OrdinalIgnoreCase))
                .Where(p =>
                {
                    var name = Path.GetFileNameWithoutExtension(p);
                    return name.Equals(stem, StringComparison.OrdinalIgnoreCase)
                           || name.StartsWith(stem + ".", StringComparison.OrdinalIgnoreCase)
                           || name.StartsWith(stem + " ", StringComparison.OrdinalIgnoreCase);
                })
                .ToList();
        }
        catch
        {
            return null;
        }

        if (candidates.Count == 0) return null;
        return candidates.OrderByDescending(ScoreSidecar).ThenBy(p => p.Length).First();
    }

    public static IReadOnlyList<string> GetUpcoming(
        IReadOnlyList<SubtitleCue> cues,
        double fromSeconds,
        string? currentText,
        int count,
        double maxAheadSeconds = 0)
    {
        if (cues.Count == 0 || count <= 0)
            return Array.Empty<string>();
        var horizon = maxAheadSeconds > 0 ? fromSeconds + maxAheadSeconds : double.PositiveInfinity;

        var currentFp = SubtitleText.Fingerprint(currentText);
        var startIndex = 0;
        var foundCurrent = false;

        if (currentFp.Length > 0)
        {
            for (var i = 0; i < cues.Count; i++)
            {
                var cue = cues[i];
                if (cue.End < fromSeconds - 1.5) continue;
                if (cue.Start > fromSeconds + 8) break;
                if (string.Equals(SubtitleText.Fingerprint(cue.Text), currentFp, StringComparison.OrdinalIgnoreCase))
                {
                    startIndex = i + 1;
                    foundCurrent = true;
                    break;
                }
            }
        }

        if (!foundCurrent)
        {
            startIndex = 0;
            for (var i = 0; i < cues.Count; i++)
            {
                if (cues[i].End > fromSeconds + 0.04)
                {
                    startIndex = cues[i].Start <= fromSeconds + 0.12 ? i + 1 : i;
                    break;
                }
                startIndex = i + 1;
            }
        }

        var lines = new List<string>(count);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (currentFp.Length > 0) seen.Add(currentFp);
        for (var i = startIndex; i < cues.Count && lines.Count < count; i++)
        {
            if (cues[i].Start > horizon)
                break;
            var text = cues[i].Text;
            if (!SubtitleText.ShouldTranslate(text, out var cleaned)) continue;
            var fp = SubtitleText.Fingerprint(cleaned);
            if (fp.Length == 0 || !seen.Add(fp)) continue;
            lines.Add(cleaned);
        }
        return lines;
    }

    private static int ScoreSidecar(string path)
    {
        var name = Path.GetFileNameWithoutExtension(path).ToLowerInvariant();
        var ext = Path.GetExtension(path).ToLowerInvariant();
        var score = 10;
        if (ext == ".srt") score += 3;
        else if (ext is ".ass" or ".ssa") score += 2;
        else if (ext == ".vtt") score += 1;

        if (ContainsToken(name, "zh") || ContainsToken(name, "chs") || ContainsToken(name, "cht")
            || ContainsToken(name, "cn") || ContainsToken(name, "sc") || ContainsToken(name, "tc")
            || ContainsToken(name, "chi") || name.Contains("chinese", StringComparison.Ordinal))
            score -= 40;

        if (ContainsToken(name, "en") || ContainsToken(name, "eng")
            || name.Contains("english", StringComparison.Ordinal))
            score += 30;

        return score;
    }

    private static bool ContainsToken(string name, string token)
    {
        var padded = "." + name + ".";
        return padded.Contains("." + token + ".", StringComparison.Ordinal)
               || padded.Contains("." + token + "-", StringComparison.Ordinal)
               || padded.Contains("-" + token + ".", StringComparison.Ordinal);
    }

    private static IReadOnlyList<SubtitleCue> ParseAss(string content)
    {
        var cues = new List<SubtitleCue>();
        using var reader = new StringReader(content);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (!line.StartsWith("Dialogue:", StringComparison.OrdinalIgnoreCase))
                continue;
            var rest = line["Dialogue:".Length..].TrimStart();
            var parts = SplitAssDialogue(rest);
            if (parts.Length < 10
                || string.IsNullOrWhiteSpace(parts[1])
                || string.IsNullOrWhiteSpace(parts[2]))
                continue;
            if (!TryParseAssTime(parts[1], out var start) || !TryParseAssTime(parts[2], out var end))
                continue;
            var text = SubtitleText.Normalize(string.Join(",", parts.Skip(9)));
            if (text.Length == 0) continue;
            if (end < start) end = start;
            cues.Add(new SubtitleCue(start, end, text));
        }
        return cues;
    }

    private static string[] SplitAssDialogue(string rest)
    {
        var parts = new string[10];
        Array.Fill(parts, string.Empty);
        var idx = 0;
        var start = 0;
        for (var i = 0; i < rest.Length && idx < 9; i++)
        {
            if (rest[i] != ',') continue;
            parts[idx++] = rest[start..i].Trim();
            start = i + 1;
        }
        if (start <= rest.Length)
            parts[Math.Min(idx, 9)] = rest[start..];
        return parts;
    }

    private static IReadOnlyList<SubtitleCue> ParseTimedBlocks(string content, bool vtt)
    {
        var cues = new List<SubtitleCue>();
        using var reader = new StringReader(content);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            if (vtt && (line.StartsWith("WEBVTT", StringComparison.OrdinalIgnoreCase)
                        || line.StartsWith("NOTE", StringComparison.OrdinalIgnoreCase)
                        || line.StartsWith("STYLE", StringComparison.OrdinalIgnoreCase)
                        || line.StartsWith("REGION", StringComparison.OrdinalIgnoreCase)))
                continue;

            if (!TryParseTimeline(line, out var start, out var end))
                continue;

            var textLines = new List<string>();
            while ((line = reader.ReadLine()) is not null)
            {
                if (line.Length == 0) break;
                if (line.StartsWith("NOTE", StringComparison.OrdinalIgnoreCase)) continue;
                textLines.Add(line);
            }

            var raw = string.Join("\n", textLines);
            if (vtt)
                raw = Regex.Replace(raw, @"<[^>]+>", "");
            var text = SubtitleText.Normalize(raw);
            if (text.Length == 0) continue;
            if (end < start) end = start;
            cues.Add(new SubtitleCue(start, end, text));
        }
        return cues;
    }

    private static bool TryParseTimeline(string line, out double start, out double end)
    {
        start = 0;
        end = 0;
        var m = Timeline.Match(line);
        if (m.Success)
        {
            start = ToSeconds(m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value, m.Groups[4].Value);
            end = ToSeconds(m.Groups[5].Value, m.Groups[6].Value, m.Groups[7].Value, m.Groups[8].Value);
            return true;
        }

        m = VttShort.Match(line);
        if (!m.Success) return false;
        start = ToSeconds("0", m.Groups[1].Value, m.Groups[2].Value, m.Groups[3].Value);
        end = ToSeconds("0", m.Groups[4].Value, m.Groups[5].Value, m.Groups[6].Value);
        return true;
    }

    private static bool TryParseAssTime(string value, out double seconds)
    {
        seconds = 0;
        var parts = value.Trim().Split(':');
        if (parts.Length != 3) return false;
        if (!int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var h)) return false;
        if (!int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var m)) return false;
        if (!double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out var s)) return false;
        seconds = h * 3600 + m * 60 + s;
        return true;
    }

    private static double ToSeconds(string h, string m, string s, string frac)
    {
        var hours = int.Parse(h, CultureInfo.InvariantCulture);
        var minutes = int.Parse(m, CultureInfo.InvariantCulture);
        var sec = int.Parse(s, CultureInfo.InvariantCulture);
        var f = frac.PadRight(3, '0')[..3];
        var ms = int.Parse(f, CultureInfo.InvariantCulture);
        return hours * 3600 + minutes * 60 + sec + ms / 1000.0;
    }
}
