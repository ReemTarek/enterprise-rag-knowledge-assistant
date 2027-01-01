using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace EnterpriseRag.Application.Answers;

/// <summary>
/// The rules that turn a raw model reply into the answer a user may see, shared by the stateless route and the conversation stream:
/// the <c>NO_ANSWER</c> sentinel (prompt <c>answer-v2</c>), the marker sanitising and the zero-valid-citation rule of Phase 4. Pure and
/// stateless; it never logs and never throws for model text.
/// </summary>
public static class AnswerText
{
    /// <summary>The reply the prompt asks for when the context lacks the answer. Language-independent on purpose.</summary>
    public const string Sentinel = "NO_ANSWER";

    // Digits accepted inside a marker: ASCII, Arabic-Indic (U+0660-0669), Eastern Arabic-Indic/Persian (U+06F0-06F9) and fullwidth
    // (U+FF10-FF19). A model answering in Arabic may write the marker in its own digits; those map to their ASCII value so the citation
    // survives. Digits of any other script are NOT markers (the bracket stays plain text). Explicit ranges instead of \d: \d matches every
    // Unicode digit and int.Parse then throws. The run length is unbounded here and capped in ParseMarker (a number that long is not a marker).
    private const string Digit = @"[0-9\u0660-\u0669\u06F0-\u06F9\uFF10-\uFF19]";

    private const int MaxMarkerDigits = 6;

    private static readonly Regex MarkerGroup = new(
        @"(?<space>[ \t]*)\[\s*(?<nums>" + Digit + "+(?:\\s*[,;،]\\s*" + Digit + @"+)*)\s*\]", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    /// <summary>
    /// True when the reply, ignoring leading whitespace and invisible marks (see <see cref="TrimIgnorable"/>), is the sentinel as a whole word:
    /// <c>NO_ANSWER</c> (ordinal, case-sensitive) followed by the end of the text or by a character that does not continue a word (a letter,
    /// digit, underscore or combining mark does). <c>NO_ANSWER: ...</c>, <c>NO_ANSWER [1]</c> and <c>NO_ANSWER</c> followed by an emoji or
    /// punctuation count; <c>no_answer</c>, <c>NO_ANSWERING</c> and <c>NO_ANSWER</c> followed by a combining mark do not.
    /// </summary>
    public static bool IsNoAnswer(string reply)
    {
        ArgumentNullException.ThrowIfNull(reply);
        return StartsWithSentinel(TrimIgnorable(reply.AsSpan()));
    }

    /// <summary>
    /// Leading characters that do not count as the start of the reply: whitespace plus the invisible marks a model or a transport may put in
    /// front of text, U+200B zero-width space, U+FEFF byte order mark / zero-width no-break space, U+200E and U+200F left-to-right and
    /// right-to-left marks (.NET does not treat these as white space). Shared by <see cref="IsNoAnswer"/> and the stream hold-back.
    /// </summary>
    internal static ReadOnlySpan<char> TrimIgnorable(ReadOnlySpan<char> text)
    {
        var start = 0;
        while (start < text.Length && (char.IsWhiteSpace(text[start]) || text[start] is '\u200B' or '\uFEFF' or '\u200E' or '\u200F'))
        {
            start++;
        }

        return text[start..];
    }

    /// <summary>The whole-word rule of <see cref="IsNoAnswer"/> for text already trimmed at the start (shared with the stream hold-back).</summary>
    internal static bool StartsWithSentinel(ReadOnlySpan<char> trimmed) =>
        trimmed.StartsWith(Sentinel, StringComparison.Ordinal)
        && (trimmed.Length == Sentinel.Length || !ContinuesAWord(trimmed[Sentinel.Length..]));

    /// <summary>True when the first character (a whole code point, so an astral letter counts) is a letter, digit, underscore or combining mark.</summary>
    internal static bool ContinuesAWord(ReadOnlySpan<char> text)
    {
        if (!System.Text.Rune.TryGetRuneAt(text.ToString(), 0, out var rune))
        {
            return false; // a lone surrogate is no letter
        }

        return System.Text.Rune.IsLetterOrDigit(rune)
               || rune.Value == '_'
               || System.Text.Rune.GetUnicodeCategory(rune) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;
    }

    /// <summary>
    /// The sentinel gives the insufficient-information answer in the question's language (whatever else, even a valid marker, follows it).
    /// Otherwise markers <c>[n]</c> that do not map to a chunk are stripped, citations are kept for the markers that remain, and a reply
    /// without any valid citation is insufficient information too (an uncited statement is not a grounded answer; the model text is discarded).
    /// </summary>
    public static AnswerDto Finalize(string rawReply, IReadOnlyList<RetrievedChunk> chunks, string language)
    {
        ArgumentNullException.ThrowIfNull(rawReply);
        ArgumentNullException.ThrowIfNull(chunks);
        if (IsNoAnswer(rawReply))
        {
            return Insufficient(language);
        }

        var (text, markers) = SanitizeMarkers(rawReply, chunks.Count);
        if (markers.Count == 0)
        {
            return Insufficient(language);
        }

        var citations = markers
            .Select(n => chunks[n - 1] is var c
                ? new CitationDto(n, c.DocumentId, c.DocumentTitle, c.VersionId, c.VersionNumber, c.PageStart, c.PageEnd, c.Heading, c.ChunkId, c.Score)
                : null!)
            .ToList();
        return new AnswerDto(text.Trim(), language, false, citations);
    }

    public static string InsufficientText(string language) => language switch
    {
        "ar" => "لا تتوفر معلومات كافية في المستندات المتاحة للإجابة عن هذا السؤال.",
        "de" => "Die verfügbaren Dokumente enthalten nicht genügend Informationen, um diese Frage zu beantworten.",
        _ => "There is not enough information in the available documents to answer this question.",
    };

    private static AnswerDto Insufficient(string language) => new(InsufficientText(language), language, true, []);

    /// <summary>Keeps only markers that exist (1..count); a bracket that holds several numbers is rewritten as adjacent single markers.</summary>
    private static (string Text, List<int> Markers) SanitizeMarkers(string text, int count)
    {
        var found = new SortedSet<int>();
        var cleaned = MarkerGroup.Replace(text, match =>
        {
            var valid = match.Groups["nums"].Value
                .Split([',', ';', '،'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(ParseMarker)
                .Where(n => n >= 1 && n <= count)
                .Distinct()
                .ToList();
            if (valid.Count == 0)
            {
                return string.Empty; // an invented source: the marker goes, together with the space in front of it
            }

            foreach (var n in valid)
            {
                found.Add(n);
            }

            var rebuilt = new StringBuilder(match.Groups["space"].Value);
            foreach (var n in valid)
            {
                rebuilt.Append('[').Append(n.ToString(CultureInfo.InvariantCulture)).Append(']');
            }

            return rebuilt.ToString();
        });
        return (cleaned, found.ToList());
    }

    /// <summary>The marker number of a run of accepted digits, or 0 (never a valid marker) when it is longer than <see cref="MaxMarkerDigits"/>.</summary>
    private static int ParseMarker(string digits)
    {
        if (digits.Length > MaxMarkerDigits)
        {
            return 0;
        }

        var value = 0;
        foreach (var c in digits)
        {
            var digit = c switch
            {
                >= '0' and <= '9' => c - '0',
                >= '\u0660' and <= '\u0669' => c - '\u0660',
                >= '\u06F0' and <= '\u06F9' => c - '\u06F0',
                >= '\uFF10' and <= '\uFF19' => c - '\uFF10',
                _ => 0,
            };
            value = (value * 10) + digit;
        }

        return value;
    }
}
