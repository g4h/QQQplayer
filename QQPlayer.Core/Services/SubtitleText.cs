using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace QQPlayer.Core.Services;

/// <summary>Shared subtitle text cleanup so cache keys, parsers, and translation agree.</summary>
public static class SubtitleText
{
    private static readonly Regex AssOverride = new(@"\{[^}]*\}", RegexOptions.Compiled);
    private static readonly Regex Whitespace = new(@"\s+", RegexOptions.Compiled);
    private static readonly Regex SpecialToken = new(
        @"<\|[^|>\n]{0,48}\|?>?|<\|?im_(?:end|start)\|?>?|<\|endoftext\|?>?|<\|extra_\d+\|?>?",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);
    private static readonly Regex TruncatedChatToken = new(
        @"\s*<\|?[A-Za-z][\w.|]{0,32}\s*$",
        RegexOptions.Compiled);
    private static readonly Regex ByteToken = new(@"<0x[0-9A-Fa-f]{2}>", RegexOptions.Compiled);
    private static readonly Regex XmlTag = new(@"</?[A-Za-z][\w:.\-]{0,32}>", RegexOptions.Compiled);
    private static readonly Regex NumberPrefix = new(@"^(?:\[)?\d{1,2}(?:[\.\)\]、:：]|\s)+", RegexOptions.Compiled);
    private static readonly Regex Invisible = new(
        @"[\u0000-\u0008\u000B\u000C\u000E-\u001F\u007F\uFEFF\u200B-\u200F\u202A-\u202E\u2060\u2066-\u2069]",
        RegexOptions.Compiled);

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
        var kana = 0;
        var hangul = 0;
        foreach (var ch in cleaned)
        {
            if (ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z') letters++;
            else if (ch >= 0x4E00 && ch <= 0x9FFF) cjk++;
            else if (IsKana(ch)) kana++;
            else if (ch is >= '\uAC00' and <= '\uD7AF') hangul++;
        }

        // Already Chinese running text (no kana/hangul to mark it as JA/KO).
        if (cjk > 0 && kana < 2 && hangul < 2 && letters < 2)
            return false;
        return letters >= 2 || kana >= 2 || hangul >= 2;
    }

    public static bool IsMostlyLatin(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var letters = 0;
        foreach (var ch in text)
        {
            if (ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z') letters++;
        }
        return letters >= 2;
    }

    private static bool IsKana(char ch) =>
        ch is (>= '\u3040' and <= '\u309F')
            or (>= '\u30A0' and <= '\u30FF')
            or (>= '\u31F0' and <= '\u31FF')
            or (>= '\uFF66' and <= '\uFF9D');

    public static bool LooksLikeChinese(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return false;
        var cjk = 0;
        var latin = 0;
        foreach (var ch in text)
        {
            if (ch >= 0x4E00 && ch <= 0x9FFF) cjk++;
            else if (ch is >= 'A' and <= 'Z' or >= 'a' and <= 'z') latin++;
        }
        return cjk > 0 && cjk >= latin;
    }

    public static string FlattenLine(string text)
        => Whitespace.Replace(text.Replace('\r', ' ').Replace('\n', ' '), " ").Trim();

    /// <summary>
    /// Drop tokenizer leftovers, replacement chars, and other leading junk that
    /// local models sometimes emit before the actual Chinese translation.
    /// </summary>
    public static string SanitizeTranslation(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;

        var s = text.Replace('\u2581', ' ').Replace("\uFFFD", "");
        s = SpecialToken.Replace(s, "");
        s = TruncatedChatToken.Replace(s, "");
        s = ByteToken.Replace(s, "");
        s = XmlTag.Replace(s, "");
        s = Invisible.Replace(s, "");
        s = FlattenLine(s);
        s = SpecialToken.Replace(s, "");
        s = TruncatedChatToken.Replace(s, "");
        if (s.Length == 0) return string.Empty;

        foreach (var prefix in new[] { "翻译：", "译文：", "中文：", "简体中文：", "Translation:", "Chinese:", "输出：", "答：" })
        {
            if (s.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                s = s[prefix.Length..].Trim();
        }

        s = NumberPrefix.Replace(s, "").Trim();
        s = TrimGarbageRunes(s);
        s = s.Trim().Trim('"', '\'', '“', '”', '「', '」', '【', '】');
        s = TrimGarbageRunes(s);
        return s.Trim();
    }

    private static string TrimGarbageRunes(string s)
    {
        var runes = s.EnumerateRunes().ToList();
        var start = 0;
        while (start < runes.Count && IsGarbageTranslationRune(runes[start]))
            start++;
        var end = runes.Count;
        while (end > start && IsGarbageTranslationRune(runes[end - 1]))
            end--;
        if (start == 0 && end == runes.Count) return s;
        if (start >= end) return string.Empty;

        var sb = new StringBuilder();
        for (var i = start; i < end; i++)
            sb.Append(runes[i].ToString());
        return sb.ToString();
    }

    private static bool IsGarbageTranslationRune(Rune r)
    {
        var v = r.Value;
        if (v is '♪' or '♫') return false;
        if (v is '\uFFFD' or '<' or '>' or '|' or '*' or '`' or '~' or '^' or '\\' or '#' or '_')
            return true;
        if (v is >= 0x2500 and <= 0x259F) return true;
        if (v is >= 0xE000 and <= 0xF8FF) return true;
        if (v is >= 0xF0000 and <= 0xFFFFD) return true;
        if (v is >= 0x100000 and <= 0x10FFFD) return true;
        if (v < 128 && !char.IsLetterOrDigit((char)v) && v is not '(' and not '[' and not '\'' and not '"')
            return true;

        var cat = Rune.GetUnicodeCategory(r);
        return cat is UnicodeCategory.Control
            or UnicodeCategory.Format
            or UnicodeCategory.PrivateUse
            or UnicodeCategory.Surrogate
            or UnicodeCategory.OtherNotAssigned
            or UnicodeCategory.OtherSymbol
            or UnicodeCategory.ModifierSymbol;
    }
}
