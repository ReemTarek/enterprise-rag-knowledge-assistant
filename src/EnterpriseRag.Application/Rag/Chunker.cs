using System.Globalization;
using System.Text;

namespace EnterpriseRag.Application.Rag;

/// <summary>One retrievable piece of a document. Token count uses <see cref="TokenEstimator"/>.</summary>
public sealed record TextChunk(int Index, string Text, int TokenCount, int? PageStart, int? PageEnd, string? Heading);

/// <summary>
/// Splits normalized sections into chunks of at most <c>chunkSize</c> estimated tokens. Text is packed paragraph by
/// paragraph; a paragraph that does not fit is cut at sentence ends (<c>. ! ? ؟ 。</c>); a sentence that still does not
/// fit is cut at words, and a single word longer than a chunk is cut on grapheme boundaries (never inside a combining
/// sequence or a surrogate pair). Each chunk after the first begins with up to <c>overlap</c> tokens of trailing text from
/// the chunk before it (at most half of that chunk). Page range and heading come from the units that are new in the
/// chunk (not the overlap). Pure and deterministic.
/// </summary>
public static class Chunker
{
    private const int CharsPerToken = 4;

    private readonly record struct Unit(string Text, int Tokens, int? Page, string? Heading, bool ParagraphStart);

    public static IReadOnlyList<TextChunk> Split(IReadOnlyList<ExtractedSection> sections, int chunkSize, int overlap)
    {
        ArgumentNullException.ThrowIfNull(sections);
        ArgumentOutOfRangeException.ThrowIfLessThan(chunkSize, 1);
        ArgumentOutOfRangeException.ThrowIfNegative(overlap);
        ArgumentOutOfRangeException.ThrowIfGreaterThanOrEqual(overlap, chunkSize);

        var chunks = new List<TextChunk>();
        var current = new Builder();
        var carry = string.Empty;

        foreach (var unit in Units(sections, chunkSize, chunkSize - overlap))
        {
            if (current.NewTokens > 0 && current.Tokens + unit.Tokens > chunkSize)
            {
                var emitted = current.ToChunk(chunks.Count);
                chunks.Add(emitted);
                carry = TrailingText(emitted.Text, emitted.TokenCount, overlap);
                current = new Builder();
            }

            if (current.NewTokens == 0)
            {
                current.SetOverlap(FitOverlap(carry, unit.Tokens, chunkSize));
                carry = string.Empty;
            }

            current.Add(unit);
        }

        if (current.NewTokens > 0)
        {
            chunks.Add(current.ToChunk(chunks.Count));
        }

        return chunks;
    }

    private sealed class Builder
    {
        private readonly StringBuilder _text = new();
        private int? _pageMin;
        private int? _pageMax;
        private string? _heading;
        private bool _hasHeadingSource;

        public int Tokens { get; private set; }

        public int NewTokens { get; private set; }

        public void SetOverlap(string overlapText)
        {
            if (overlapText.Length == 0)
            {
                return;
            }

            _text.Append(overlapText);
            Tokens = TokenEstimator.Estimate(overlapText);
        }

        public void Add(Unit unit)
        {
            if (_text.Length > 0)
            {
                _text.Append(unit.ParagraphStart && NewTokens > 0 ? "\n\n" : " ");
            }

            _text.Append(unit.Text);
            Tokens += unit.Tokens;
            NewTokens += unit.Tokens;
            if (!_hasHeadingSource)
            {
                _heading = unit.Heading;
                _hasHeadingSource = true;
            }

            if (unit.Page is { } page)
            {
                _pageMin = _pageMin is { } min ? Math.Min(min, page) : page;
                _pageMax = _pageMax is { } max ? Math.Max(max, page) : page;
            }
        }

        public TextChunk ToChunk(int index)
        {
            var text = _text.ToString();
            return new TextChunk(index, text, TokenEstimator.Estimate(text), _pageMin, _pageMax, _heading);
        }
    }

    /// <param name="pieceSize">Largest size of the pieces cut from over-long text: leaves room for the overlap in the next chunk.</param>
    private static IEnumerable<Unit> Units(IReadOnlyList<ExtractedSection> sections, int chunkSize, int pieceSize)
    {
        foreach (var section in sections)
        {
            if (string.IsNullOrWhiteSpace(section.Text))
            {
                continue;
            }

            foreach (var paragraph in section.Text.Split("\n\n", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                var tokens = TokenEstimator.Estimate(paragraph);
                if (tokens <= chunkSize)
                {
                    yield return new Unit(paragraph, tokens, section.Page, section.Heading, ParagraphStart: true);
                    continue;
                }

                var first = true;
                foreach (var sentence in SplitSentences(paragraph))
                {
                    var sentenceTokens = TokenEstimator.Estimate(sentence);
                    if (sentenceTokens <= chunkSize)
                    {
                        yield return new Unit(sentence, sentenceTokens, section.Page, section.Heading, first);
                        first = false;
                        continue;
                    }

                    foreach (var piece in SplitOversize(sentence, pieceSize))
                    {
                        yield return new Unit(piece, TokenEstimator.Estimate(piece), section.Page, section.Heading, first);
                        first = false;
                    }
                }
            }
        }
    }

    private static IEnumerable<string> SplitSentences(string paragraph)
    {
        var start = 0;
        for (var i = 0; i < paragraph.Length; i++)
        {
            var c = paragraph[i];
            if (c is not ('.' or '!' or '?' or '؟' or '。'))
            {
                continue;
            }

            var end = i + 1;
            var cjk = c == '。';
            if (end < paragraph.Length && !cjk && !char.IsWhiteSpace(paragraph[end]))
            {
                continue; // "3.5", "e.g.x", "?!": not a sentence end yet
            }

            var sentence = paragraph[start..end].Trim();
            if (sentence.Length > 0)
            {
                yield return sentence;
            }

            start = end;
        }

        var tail = paragraph[start..].Trim();
        if (tail.Length > 0)
        {
            yield return tail;
        }
    }

    /// <summary>Cuts text that does not fit one chunk at word boundaries, and over-long words at grapheme boundaries.</summary>
    private static IEnumerable<string> SplitOversize(string text, int chunkSize)
    {
        var maxChars = checked(chunkSize * CharsPerToken);
        var line = new StringBuilder();
        var lineTokens = 0;

        foreach (var word in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            var wordTokens = TokenEstimator.Estimate(word);
            if (wordTokens > chunkSize)
            {
                if (line.Length > 0)
                {
                    yield return line.ToString();
                    line.Clear();
                    lineTokens = 0;
                }

                foreach (var piece in HardSplit(word, maxChars))
                {
                    yield return piece;
                }

                continue;
            }

            if (lineTokens + wordTokens > chunkSize)
            {
                yield return line.ToString();
                line.Clear();
                lineTokens = 0;
            }

            if (line.Length > 0)
            {
                line.Append(' ');
            }

            line.Append(word);
            lineTokens += wordTokens;
        }

        if (line.Length > 0)
        {
            yield return line.ToString();
        }
    }

    private static IEnumerable<string> HardSplit(string word, int maxChars)
    {
        var piece = new StringBuilder();
        var elements = StringInfo.GetTextElementEnumerator(word);
        while (elements.MoveNext())
        {
            var element = (string)elements.Current;
            if (piece.Length > 0 && piece.Length + element.Length > maxChars)
            {
                yield return piece.ToString();
                piece.Clear();
            }

            piece.Append(element); // a single oversize grapheme cluster still advances: no infinite loop
        }

        if (piece.Length > 0)
        {
            yield return piece.ToString();
        }
    }

    /// <summary>The trailing words of a chunk worth about <paramref name="overlap"/> tokens (at most half the chunk).</summary>
    private static string TrailingText(string text, int tokens, int overlap)
    {
        var budget = Math.Min(overlap, tokens / 2);
        if (budget <= 0)
        {
            return string.Empty;
        }

        var words = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var taken = 0;
        var start = words.Length;
        while (start > 0)
        {
            var cost = TokenEstimator.Estimate(words[start - 1]);
            if (taken + cost > budget)
            {
                break;
            }

            taken += cost;
            start--;
        }

        return string.Join(' ', words[start..]);
    }

    /// <summary>Drops leading overlap words until the overlap plus the first new unit fit in one chunk.</summary>
    private static string FitOverlap(string overlapText, int firstUnitTokens, int chunkSize)
    {
        if (overlapText.Length == 0)
        {
            return overlapText;
        }

        var words = overlapText.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        var start = 0;
        var total = TokenEstimator.Estimate(overlapText);
        while (start < words.Length && total + firstUnitTokens > chunkSize)
        {
            total -= TokenEstimator.Estimate(words[start]);
            start++;
        }

        return string.Join(' ', words[start..]);
    }
}
