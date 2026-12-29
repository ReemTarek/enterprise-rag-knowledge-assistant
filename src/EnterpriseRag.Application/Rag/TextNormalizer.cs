using System.Globalization;
using System.Text;

namespace EnterpriseRag.Application.Rag;

/// <summary>
/// Normalizes extracted text so retrieval sees one canonical form: NFC; Arabic presentation forms folded to the base
/// letters (NFKC for those two ranges only, never elsewhere); tatweel and harakat removed (letters kept); bidi and
/// format controls and control characters removed (ZWNJ kept: it is meaningful in Persian and some Arabic words);
/// whitespace collapsed with paragraph breaks kept as a blank line; line-break hyphenation joined. Latin letters,
/// <c>ß</c> and umlauts are never altered.
/// </summary>
public static class TextNormalizer
{
    private const char Tatweel = '\u0640';

    public static string Normalize(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var cleaned = Clean(text);
        if (cleaned.Length == 0)
        {
            return string.Empty;
        }

        var composed = cleaned.Normalize(NormalizationForm.FormC);
        return Layout(composed);
    }

    /// <summary>Per character pass: fold presentation forms, drop controls/diacritics, unify line breaks. No Unicode normalization yet.</summary>
    private static string Clean(string text)
    {
        var sb = new StringBuilder(text.Length);
        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (char.IsHighSurrogate(c))
            {
                if (i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
                {
                    sb.Append(c).Append(text[i + 1]);
                    i++;
                }

                continue; // a lone surrogate cannot be normalized (and would make string.Normalize throw)
            }

            if (char.IsLowSurrogate(c))
            {
                continue;
            }

            if (IsArabicPresentationForm(c))
            {
                foreach (var folded in c.ToString().Normalize(NormalizationForm.FormKC))
                {
                    AppendCleaned(sb, folded);
                }

                continue;
            }

            AppendCleaned(sb, c);
        }

        return sb.ToString();
    }

    private static void AppendCleaned(StringBuilder sb, char c)
    {
        switch (c)
        {
            case '\r':
                sb.Append('\n');
                return;
            case '\n':
            case '\t':
                sb.Append(c);
                return;
            case '\f':
            case '\v':
            case '\u0085':
            case '\u2028':
            case '\u2029':
                sb.Append('\n');
                return;
            case Tatweel:
            case >= '\u064B' and <= '\u0652':
            case '\u0670':
            case '\u200E':
            case '\u200F':
            case >= '\u202A' and <= '\u202E':
            case >= '\u2066' and <= '\u2069':
            case '\uFEFF':
                return;
        }

        if (char.IsControl(c))
        {
            return;
        }

        sb.Append(c);
    }

    private static bool IsArabicPresentationForm(char c) => c is >= '\uFB50' and <= '\uFDFF' or >= '\uFE70' and <= '\uFEFF';

    /// <summary>Whitespace collapse, paragraph detection and hyphenation join on already cleaned, composed text.</summary>
    private static string Layout(string text)
    {
        var paragraphs = new List<string>();
        var lines = new List<string>();

        void Flush()
        {
            if (lines.Count > 0)
            {
                paragraphs.Add(JoinLines(lines));
                lines.Clear();
            }
        }

        foreach (var rawLine in text.Split('\n'))
        {
            var line = CollapseSpaces(rawLine);
            if (line.Length == 0)
            {
                Flush();
            }
            else
            {
                lines.Add(line);
            }
        }

        Flush();
        return string.Join("\n\n", paragraphs);
    }

    private static string CollapseSpaces(string line)
    {
        var sb = new StringBuilder(line.Length);
        var pendingSpace = false;
        foreach (var c in line)
        {
            if (char.IsWhiteSpace(c))
            {
                pendingSpace = sb.Length > 0;
                continue;
            }

            if (pendingSpace)
            {
                sb.Append(' ');
                pendingSpace = false;
            }

            sb.Append(c);
        }

        return sb.ToString();
    }

    private static string JoinLines(List<string> lines)
    {
        var sb = new StringBuilder(lines[0]);
        for (var i = 1; i < lines.Count; i++)
        {
            var next = lines[i];
            if (EndsWithHyphenatedBreak(sb))
            {
                var first = FirstRune(next);
                if (first.HasValue && Rune.IsLower(first.Value))
                {
                    sb.Length--; // "Verwal-" + "tung": the hyphen was only a line-break marker
                    sb.Append(next);
                    continue;
                }

                if (first.HasValue && Rune.IsUpper(first.Value))
                {
                    sb.Append(next); // "Nord-" + "Süd": a real compound, keep the hyphen
                    continue;
                }
            }

            sb.Append(' ').Append(next);
        }

        return sb.ToString();
    }

    private static bool EndsWithHyphenatedBreak(StringBuilder sb) =>
        sb.Length >= 2 && sb[^1] == '-' && char.IsLetter(sb[^2]);

    private static Rune? FirstRune(string s) =>
        Rune.TryGetRuneAt(s, 0, out var rune) && Rune.GetUnicodeCategory(rune) != UnicodeCategory.OtherNotAssigned ? rune : null;
}
