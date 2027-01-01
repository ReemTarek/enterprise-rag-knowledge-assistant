using EnterpriseRag.Infrastructure.Ai;

namespace EnterpriseRag.Infrastructure.Tests.Ai;

public sealed class StreamingThinkStripperTests
{
    // The same inputs as ThinkBlockStripper_RemovesClosedUnclosedAndMultipleBlocks (plus a few whitespace edge cases).
    public static TheoryData<string> Inputs =>
    [
        "<think>a</think>Hi",
        "<think>a\nb</think>\n\nHi",
        "Hi<think>x</think> there",
        "<think>a</think>One<think>b</think> two",
        "<think>never closed",
        "Answer<think>never closed",
        "<think>فكرة</think>مرحبا بالعالم",
        "<think>تفكير\nطويل</think>\n\nالإجابة: ٤٢",
        "plain answer",
        string.Empty,
        "  <think>a</think>  Hi  ",
        "<THINK>a</Think>Hi",
        "Hi <think>x</think> there",
        "a < b and <thin not a tag",
        "<think>a</think> <think>b</think> Hi",
        "trailing space  ",
    ];

    private static string Stream(string input, int splitAt)
    {
        var stripper = new StreamingThinkStripper();
        return stripper.Push(input[..splitAt]) + stripper.Push(input[splitAt..]) + stripper.Complete();
    }

    [Theory]
    [MemberData(nameof(Inputs))]
    public void StreamingThinkStripper_AnySplitPoint_EqualsTheWholeTextStripper(string input)
    {
        var expected = ThinkBlockStripper.Strip(input);

        for (var split = 0; split <= input.Length; split++)
        {
            Assert.Equal(expected, Stream(input, split));
        }
    }

    [Theory]
    [MemberData(nameof(Inputs))]
    public void StreamingThinkStripper_OneCharacterPieces_EqualsTheWholeTextStripper(string input)
    {
        var stripper = new StreamingThinkStripper();
        var result = string.Concat(input.Select(c => stripper.Push(c.ToString()))) + stripper.Complete();

        Assert.Equal(ThinkBlockStripper.Strip(input), result);
    }

    [Fact]
    public void StreamingThinkStripper_TagSplitAcrossPieces_NeverLeaksFragments()
    {
        var stripper = new StreamingThinkStripper();

        var pieces = new[] { stripper.Push("<thi"), stripper.Push("nk>x</th"), stripper.Push("ink>Hi"), stripper.Complete() };

        Assert.Equal("Hi", string.Concat(pieces));
        Assert.DoesNotContain(pieces, p => p.Contains('<') || p.Contains("th", StringComparison.Ordinal));
    }

    [Fact]
    public void StreamingThinkStripper_TextIsEmittedAsItArrives_NotOnlyAtTheEnd()
    {
        var stripper = new StreamingThinkStripper();

        Assert.Equal("Hello", stripper.Push("Hello"));
        Assert.Equal(" world", stripper.Push(" world"));
    }

    [Fact]
    public void StreamingThinkStripper_UnclosedBlock_YieldsNothingMore()
    {
        var stripper = new StreamingThinkStripper();

        Assert.Equal("Answer", stripper.Push("Answer<think>reasoning"));
        Assert.Equal(string.Empty, stripper.Push(" more reasoning"));
        Assert.Equal(string.Empty, stripper.Complete());
    }

    [Fact]
    public void StreamingThinkStripper_UnclosedBlockWithAHeldPartialCloseTag_YieldsNothingAtComplete()
    {
        var stripper = new StreamingThinkStripper();

        Assert.Equal("Hi", stripper.Push("Hi<think>reasoning</thi"));
        Assert.Equal(string.Empty, stripper.Complete()); // the held "</thi" belongs to the block that never closed
    }

    [Fact]
    public void StreamingThinkStripper_HeldPartialOpenTagOutsideABlock_IsOrdinaryTextAtComplete()
    {
        var stripper = new StreamingThinkStripper();

        Assert.Equal("a", stripper.Push("a <thi"));
        Assert.Equal(" <thi", stripper.Complete());
    }
}
