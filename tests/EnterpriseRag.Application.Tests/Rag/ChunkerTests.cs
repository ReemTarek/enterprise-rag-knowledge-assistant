using System.Globalization;
using System.Text;
using EnterpriseRag.Application.Rag;

namespace EnterpriseRag.Application.Tests.Rag;

public sealed class ChunkerTests
{
    private static ExtractedSection Section(string text, int? page = null, string? heading = null) => new(text, page, heading);

    private static string Sentences(int count, string prefix = "Sentence") =>
        string.Join(' ', Enumerable.Range(0, count).Select(i => $"{prefix} number {i} says something short."));

    [Fact]
    public void Split_RespectsChunkSize_WithinTenPercent_AndOverlap()
    {
        const int size = 100;
        const int overlap = 20;
        var chunks = Chunker.Split([Section(Sentences(200))], size, overlap);

        Assert.True(chunks.Count > 3);
        for (var i = 0; i < chunks.Count; i++)
        {
            Assert.Equal(i, chunks[i].Index);
            Assert.True(chunks[i].TokenCount <= size, $"chunk {i} has {chunks[i].TokenCount} tokens");
            Assert.Equal(TokenEstimator.Estimate(chunks[i].Text), chunks[i].TokenCount);
            if (i < chunks.Count - 1)
            {
                Assert.True(chunks[i].TokenCount >= size * 0.9, $"chunk {i} has only {chunks[i].TokenCount} tokens");
            }
        }

        // The next chunk starts with trailing words of the previous one (about `overlap` tokens, never more).
        for (var i = 1; i < chunks.Count; i++)
        {
            var prevWords = chunks[i - 1].Text.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            var head = chunks[i].Text.Split(' ', StringSplitOptions.RemoveEmptyEntries).Take(3);
            var tail = string.Join(' ', prevWords.TakeLast(overlap * 2));
            Assert.Contains(string.Join(' ', head), tail);
        }
    }

    [Fact]
    public void Split_WithZeroOverlap_DoesNotRepeatText()
    {
        var chunks = Chunker.Split([Section(Sentences(60))], 50, 0);
        var joined = string.Join(' ', chunks.Select(c => c.Text));
        Assert.Equal(Sentences(60), joined);
    }

    [Fact]
    public void Split_PrefersParagraphThenSentenceBoundaries()
    {
        var paragraphs = Enumerable.Range(0, 6).Select(i => $"Paragraph {i} " + string.Join(' ', Enumerable.Repeat("alpha beta gamma delta.", 8)));
        var chunks = Chunker.Split([Section(string.Join("\n\n", paragraphs))], 70, 0);

        Assert.True(chunks.Count > 1);
        Assert.All(chunks, c => Assert.StartsWith("Paragraph", c.Text)); // chunks begin at paragraph starts
        Assert.All(chunks, c => Assert.EndsWith("delta.", c.Text.TrimEnd()));

        var longParagraph = string.Join(' ', Enumerable.Range(0, 80).Select(i => $"هل هذه الجملة رقم {i} صحيحة؟"));
        var arabic = Chunker.Split([Section(longParagraph)], 60, 0);
        Assert.True(arabic.Count > 1);
        Assert.All(arabic, c => Assert.EndsWith("؟", c.Text));
    }

    [Fact]
    public void Split_KeepsPageRangesAndHeading()
    {
        var sections = new[]
        {
            Section(Sentences(4, "First"), page: 1, heading: "Intro"),
            Section(Sentences(4, "Second"), page: 2, heading: "Body"),
            Section(Sentences(4, "Third"), page: 3, heading: null),
        };
        var chunks = Chunker.Split(sections, 120, 0);

        Assert.True(chunks.Count >= 2);
        Assert.Equal(1, chunks[0].PageStart);
        Assert.Equal("Intro", chunks[0].Heading);
        var spanning = chunks.First(c => c.PageStart != c.PageEnd);
        Assert.True(spanning.PageEnd > spanning.PageStart);
        Assert.Equal(3, chunks[^1].PageEnd);
        Assert.All(chunks, c => Assert.InRange(c.PageStart!.Value, 1, 3));
    }

    [Fact]
    public void Split_SectionsWithoutPages_HaveNullPageRange()
    {
        var chunks = Chunker.Split([Section("Hello world.")], 50, 5);
        Assert.Single(chunks);
        Assert.Null(chunks[0].PageStart);
        Assert.Null(chunks[0].PageEnd);
        Assert.Null(chunks[0].Heading);
    }

    [Fact]
    public void Split_OverlongWordRun_HardSplitsWithoutInfiniteLoop_OnGraphemeBoundaries()
    {
        // 400 flag emoji (surrogate pairs) and 300 base letters each with two combining marks: no whitespace anywhere.
        var run = new StringBuilder();
        for (var i = 0; i < 400; i++)
        {
            run.Append("\U0001F1E9\U0001F1EA");
        }

        for (var i = 0; i < 300; i++)
        {
            run.Append('e').Append('\u0301').Append('\u0323');
        }

        var text = run.ToString();
        var chunks = Chunker.Split([Section(text)], 20, 5);

        Assert.True(chunks.Count > 5);
        Assert.All(chunks, c => Assert.True(c.TokenCount <= 20));
        foreach (var chunk in chunks)
        {
            var elements = StringInfo.GetTextElementEnumerator(chunk.Text);
            var first = true;
            while (elements.MoveNext())
            {
                var element = (string)elements.Current;
                Assert.False(char.IsLowSurrogate(element[0]), "chunk starts inside a surrogate pair");
                if (first)
                {
                    Assert.NotEqual(UnicodeCategory.NonSpacingMark, CharUnicodeInfo.GetUnicodeCategory(element, 0));
                    first = false;
                }
            }
        }

        // With zero overlap the pieces rebuild the original run exactly.
        var plain = Chunker.Split([Section(text)], 20, 0);
        Assert.Equal(text, string.Concat(plain.Select(c => c.Text)));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   \n\n\t ")]
    public void Split_EmptyOrWhitespace_ReturnsNoChunks(string text) =>
        Assert.Empty(Chunker.Split([Section(text)], 100, 10));

    [Fact]
    public void Split_NoSections_ReturnsNoChunks() => Assert.Empty(Chunker.Split([], 100, 10));

    [Fact]
    public void Split_IsDeterministic()
    {
        var sections = new[] { Section(Sentences(100), 1, "A"), Section(Sentences(100, "B"), 2, "B") };
        var first = Chunker.Split(sections, 80, 15);
        var second = Chunker.Split(sections, 80, 15);
        Assert.Equal(first, second);
    }

    [Theory]
    [InlineData(0, 0)]
    [InlineData(-1, 0)]
    [InlineData(10, 10)]
    [InlineData(10, -1)]
    public void Split_InvalidSizes_Throw(int size, int overlap) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => Chunker.Split([Section("text")], size, overlap));

    [Fact]
    public void Estimate_NonEmptyIsAtLeastOne_AndMonotonic()
    {
        Assert.Equal(0, TokenEstimator.Estimate(""));
        Assert.Equal(0, TokenEstimator.Estimate("   "));
        Assert.Equal(1, TokenEstimator.Estimate("a"));
        Assert.Equal(1, TokenEstimator.Estimate("abcd"));
        Assert.Equal(2, TokenEstimator.Estimate("abcde"));
        var text = "";
        var last = 0;
        foreach (var word in new[] { "x", "hello", "straße", "مرحبا", "Übergrößenträger" })
        {
            text += " " + word;
            var now = TokenEstimator.Estimate(text);
            Assert.True(now > last);
            last = now;
        }
    }
}
