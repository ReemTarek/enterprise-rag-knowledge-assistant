using System.Text;

namespace EnterpriseRag.Infrastructure.Extraction;

/// <summary>
/// Many PDF producers (browsers, print drivers, older Word exports) draw right-to-left text as positioned glyphs in
/// left-to-right <i>visual</i> order and map glyphs back to Arabic presentation forms (U+FB50-FDFF, U+FE70-FEFF), so a
/// naive extraction returns every line reversed. This pass restores logical order for a line when its Arabic letters are
/// mostly presentation forms (the signature of shaped, visually ordered output); lines already in logical order (base
/// letters U+0600-06FF) are left alone. Embedded Latin text and digits keep their reading order. Brackets ()[]{}<> are mirrored when a line is reversed. It is a heuristic, not a
/// bidi implementation: nested directions, producers that keep marks after their base letter are
/// not handled (see docs/SECURITY.md and the Task 5 report for measured quality).
/// </summary>
public static class ArabicVisualOrder
{
    public static string Fix(string text)
    {
        if (string.IsNullOrEmpty(text) || !text.Any(IsPresentationForm))
        {
            return text;
        }

        var lines = text.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            lines[i] = FixLine(lines[i]);
        }

        return string.Join('\n', lines);
    }

    private static string FixLine(string line)
    {
        var arabic = 0;
        var presentation = 0;
        foreach (var c in line)
        {
            if (IsPresentationForm(c))
            {
                presentation++;
                arabic++;
            }
            else if (IsArabicBase(c))
            {
                arabic++;
            }
        }

        if (presentation == 0 || presentation * 2 < arabic)
        {
            return line;
        }

        var reversed = ReverseCodePoints(line);
        return RestoreLtrRuns(reversed);
    }

    private static string ReverseCodePoints(string s)
    {
        var runes = s.EnumerateRunes().ToArray();
        Array.Reverse(runes);
        var sb = new StringBuilder(s.Length);
        foreach (var rune in runes)
        {
            sb.Append(rune.Value < 128 ? Mirror((char)rune.Value).ToString() : rune.ToString());
        }

        return sb.ToString();
    }

    /// <summary>Full reversal also reversed Latin words and numbers: reverse each maximal LTR run back (joining . , : / - only between LTR characters).</summary>
    private static string RestoreLtrRuns(string s)
    {
        var chars = s.ToCharArray();
        var i = 0;
        while (i < chars.Length)
        {
            if (!IsLtr(chars[i]))
            {
                i++;
                continue;
            }

            var end = i + 1;
            while (end < chars.Length && (IsLtr(chars[end]) || (IsLtrJoiner(chars[end]) && end + 1 < chars.Length && IsLtr(chars[end + 1]))))
            {
                end++;
            }

            Array.Reverse(chars, i, end - i);
            i = end;
        }

        return new string(chars);
    }

    private static bool IsPresentationForm(char c) => c is >= '\uFB50' and <= '\uFDFF' or >= '\uFE70' and <= '\uFEFF';

    private static bool IsArabicBase(char c) => c is >= '\u0600' and <= '\u06FF' or >= '\u0750' and <= '\u077F';

    private static bool IsLtr(char c) =>
        char.IsAsciiLetterOrDigit(c)
        || (c is >= '\u0660' and <= '\u0669') // Arabic-Indic digits
        || (c is >= '\u06F0' and <= '\u06F9') // extended Arabic-Indic (Persian, Urdu) digits
        || (char.IsLetter(c) && c < '\u0590'); // Latin-1 / Latin Extended letters

    /// <summary>Neutrals that stay inside a Latin/digit run when an LTR character follows (a space between two LTR words is LTR too).</summary>
    private static bool IsLtrJoiner(char c) => c is ' ' or '.' or ',' or ':' or '/' or '-';

    /// <summary>A bracket drawn in an RTL run is a mirrored glyph: after reversing the line the character itself must be swapped.</summary>
    private static char Mirror(char c) => c switch
    {
        '(' => ')',
        ')' => '(',
        '[' => ']',
        ']' => '[',
        '{' => '}',
        '}' => '{',
        '<' => '>',
        '>' => '<',
        _ => c,
    };
}
