using System.Text;
using EnterpriseRag.Application.Rag;

namespace EnterpriseRag.Application.Tests.Rag;

/// <summary>Invariants that must hold for every input shape: size cap, overlap cap, heading source.</summary>
public sealed class ChunkerInvariantTests
{
    private static ExtractedSection Section(string text, int? page = null, string? heading = null) => new(text, page, heading);

    private static string UniqueWords(int count, Func<int, string> word) => string.Join(' ', Enumerable.Range(0, count).Select(word));

    public static TheoryData<string, string> Corpora()
    {
        var data = new TheoryData<string, string>
        {
            { "arabic-sentences", string.Join(' ', Enumerable.Range(0, 300).Select(i => $"هل الوثيقة رقم {i} تحتوي على سياسة الإجازات السنوية؟")) },
            { "arabic-words", UniqueWords(900, i => "كلمة" + new string((char)('\u0621' + (i % 26)), 1 + (i % 7)) + i) },
            { "german-sentences", string.Join(' ', Enumerable.Range(0, 300).Select(i => $"Die Übergrößenträger-Regelung Nr. {i} gilt für Straßenbahnfahrer und Äpfel.")) },
            { "german-compounds", UniqueWords(400, i => "Donaudampfschifffahrtsgesellschaftskapitänsmütze" + i) },
            { "long-words", UniqueWords(120, i => Noise(40 + (i * 7 % 300), "abcdefghijklmnopqrstuvwxyz", i) + i) },
            { "combining-marks", UniqueWords(300, i => NoiseElements(5 + (i % 40), Marks, i) + i) },
            { "one-giant-word", Noise(20_000, "abcdefghijklmnopqrstuvwxyz", 1) },
            { "flags-and-marks", NoiseElements(500, Flags, 2) + NoiseElements(400, Marks, 3) },
            { "mixed", UniqueWords(500, i => i % 5 == 0 ? "مرحبا" + i : i % 5 == 1 ? "Straße" + i : i % 5 == 2 ? "e\u0301" + i : i % 5 == 3 ? Noise(90, "abcdefghij", i) + i : "word" + i) },
        };
        return data;
    }

    [Theory]
    [MemberData(nameof(Corpora))]
    public void Split_NoChunkEverExceedsChunkSize_AndOverlapNeverExceedsConfiguredAmount(string name, string text)
    {
        foreach (var (size, overlap) in new[] { (30, 0), (30, 8), (60, 20), (100, 40), (7, 3) })
        {
            var chunks = Chunker.Split([Section(text)], size, overlap);

            Assert.NotEmpty(chunks);
            for (var i = 0; i < chunks.Count; i++)
            {
                Assert.True(chunks[i].TokenCount <= size, $"{name} size={size}: chunk {i} has {chunks[i].TokenCount} tokens");
                Assert.Equal(TokenEstimator.Estimate(chunks[i].Text), chunks[i].TokenCount);
                if (i > 0)
                {
                    var shared = SharedBoundaryTokens(chunks[i - 1].Text, chunks[i].Text);
                    Assert.True(shared <= overlap, $"{name} size={size} overlap={overlap}: chunks {i - 1}/{i} share {shared} tokens");
                }
            }
        }
    }

    [Fact]
    public void Split_OverlapIsActuallyApplied_ForSentenceText()
    {
        // Guards the overlap assertion above from passing vacuously: with overlap on, neighbouring chunks do share text.
        var text = UniqueWords(400, i => $"unique{i}");
        var chunks = Chunker.Split([Section(text)], 50, 12);

        for (var i = 1; i < chunks.Count; i++)
        {
            var shared = SharedBoundaryTokens(chunks[i - 1].Text, chunks[i].Text);
            Assert.InRange(shared, 1, 12);
        }
    }

    [Fact]
    public void Split_ChunkHeading_IsThatOfItsFirstUnit_AcrossAHeadingBoundary()
    {
        // Every sentence is 9 tokens; chunk size 40 packs 4. Five sentences per section: chunk 1 = last A sentence + three B ones.
        string Section5(string tag) => string.Join(' ', Enumerable.Repeat($"{tag} a b c d e f g h.", 5));
        var chunks = Chunker.Split([Section(Section5("AAA"), 1, "Alpha"), Section(Section5("BBB"), 2, "Beta"), Section(Section5("CCC"), 3, "Gamma")], 40, 0);

        foreach (var chunk in chunks)
        {
            var tag = chunk.Text[..3];
            Assert.Equal(tag switch { "AAA" => "Alpha", "BBB" => "Beta", _ => "Gamma" }, chunk.Heading);
        }

        var spanning = chunks.Single(ch => ch.Text.Contains("AAA", StringComparison.Ordinal) && ch.Text.Contains("BBB", StringComparison.Ordinal));
        Assert.Equal("Alpha", spanning.Heading);
        Assert.Equal(1, spanning.PageStart);
        Assert.Equal(2, spanning.PageEnd);
    }

    [Fact]
    public void Split_ChunkStartingWithOverlap_TakesTheHeadingOfItsFirstNewUnit()
    {
        // Section A fills chunk 0 exactly; chunk 1 begins with overlap text from A but its first new unit is in B.
        string Sentences4(string tag) => string.Join(' ', Enumerable.Repeat($"{tag} a b c d e f g h.", 4));
        var chunks = Chunker.Split([Section(Sentences4("AAA"), 1, "Alpha"), Section(Sentences4("BBB"), 2, "Beta")], 40, 10);

        Assert.Equal("Alpha", chunks[0].Heading);
        Assert.StartsWith("e f g h. BBB", chunks[1].Text, StringComparison.Ordinal); // overlap (shrunk to fit beside the 36-token B paragraph) from section A
        Assert.DoesNotContain("AAA", chunks[1].Text, StringComparison.Ordinal);
        Assert.Contains("BBB", chunks[1].Text, StringComparison.Ordinal);
        Assert.Equal("Beta", chunks[1].Heading);
    }

    private static readonly string[] Flags = [.. Enumerable.Range(0, 12).Select(i => char.ConvertFromUtf32(0x1F1E6 + i) + char.ConvertFromUtf32(0x1F1E6 + ((i * 5 + 3) % 26)))];

    private static readonly string[] Marks = [.. "abcdefghijkl".Select(c => c + "\u0301\u0323")];

    private static string Noise(int length, string alphabet, int seed)
    {
        var state = (uint)(seed * 2654435761u + 12345u);
        var sb = new StringBuilder(length);
        for (var i = 0; i < length; i++)
        {
            state = (state * 1664525u) + 1013904223u;
            sb.Append(alphabet[(int)((state >> 16) % (uint)alphabet.Length)]);
        }

        return sb.ToString();
    }

    private static string NoiseElements(int count, string[] elements, int seed)
    {
        var state = (uint)(seed * 2654435761u + 999u);
        var sb = new StringBuilder();
        for (var i = 0; i < count; i++)
        {
            state = (state * 1664525u) + 1013904223u;
            sb.Append(elements[(int)((state >> 16) % (uint)elements.Length)]);
        }

        return sb.ToString();
    }

    /// <summary>Estimated tokens of the longest whole-word run that ends <paramref name="previous"/> and starts <paramref name="next"/>.</summary>
    private static int SharedBoundaryTokens(string previous, string next)
    {
        var p = previous.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        var n = next.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        for (var k = Math.Min(p.Length, n.Length); k > 0; k--)
        {
            if (p.AsSpan(p.Length - k).SequenceEqual(n.AsSpan(0, k)))
            {
                return TokenEstimator.Estimate(string.Join(' ', n.Take(k)));
            }
        }

        return 0;
    }
}
