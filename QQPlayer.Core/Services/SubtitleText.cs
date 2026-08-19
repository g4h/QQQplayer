using System.Text.RegularExpressions;

namespace QQPlayer.Core.Services;

/// <summary>Shared subtitle text cleanup so cache keys, parsers, and translation agree.</summary>
public static class SubtitleText
{
    private static readonly Regex AssOverride = new(@"\{[^}]*\}", RegexOptions.Compiled);
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);

    public static string Normalize(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        var s = AssOverride.Replace(text, "");
        s = s.Replace("\\h", " ").Replace("\\N", "\n").Replace("\\n", "\n");
        s = s.Replace("\r\n", "\n").Replace('\r', '\n');

        var lines = s.Split('\n');
        var kept = new List<string>(lines.Length);
        foreach (var line in lines)
        {
            var trimmed = line.Trim();
            if (trimmed.Length > 0)
                kept.Add(trimmed);
        }

        return string.Join("\n", kept);
    }

    public static string Fingerprint(string? text)
    {
        var n = Normalize(text);
        return n.Length == 0 ? string.Empty : Whitespace.Replace(n, " ").Trim();
    }

    public static bool ShouldTranslate(string? text, out string cleaned)
    {
        cleaned = Normalize(text);
        if (cleaned.Length == 0) return false;
        if (cleaned.All(ch => ch is '♪' or '♫' or '.' or '-' or '—' or ' ' or '\n' or '\r'))
            return false;

        var letters = 0;
        var cjk = 0;
        foreach (var ch in cleaned)
        {
            if (ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z') letters++;
            else if (ch >= 0x4E00 && ch <= 0x9FFF) cjk++;
        }
        if (letters < 2) return false;
        if (cjk > 0 && cjk >= letters) return false;
        return true;
    }
}
