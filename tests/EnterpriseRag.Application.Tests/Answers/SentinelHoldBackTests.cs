using EnterpriseRag.Application.Answers;

namespace EnterpriseRag.Application.Tests.Answers;

public sealed class SentinelHoldBackTests
{
    private static string Released(IEnumerable<HoldBackDecision> decisions) =>
        string.Concat(decisions.Where(d => d.Kind == HoldBackKind.Release).Select(d => d.Text));

    [Fact]
    public void HoldBack_PiecesNoUnderscoreAnsWer_NeverReleaseAnyText()
    {
        var hold = new SentinelHoldBack();

        var decisions = new[] { hold.Push("NO_"), hold.Push("ANS"), hold.Push("WER") };

        Assert.Equal([HoldBackKind.Pending, HoldBackKind.Pending, HoldBackKind.Pending], decisions.Select(d => d.Kind));
        Assert.Equal(HoldBackKind.Sentinel, hold.Complete().Kind); // the whole word is complete only when the next character or the end arrives
        Assert.All(decisions, d => Assert.Equal(string.Empty, d.Text));
    }

    [Fact]
    public void HoldBack_DivergesEarly_ReleasesAllBufferedTextInOrder()
    {
        var hold = new SentinelHoldBack();

        var first = hold.Push("NO");
        var second = hold.Push("_A");
        var third = hold.Push("B");

        Assert.Equal(HoldBackKind.Pending, first.Kind);
        Assert.Equal(HoldBackKind.Pending, second.Kind);
        Assert.Equal((HoldBackKind.Release, "NO_AB"), (third.Kind, third.Text));
        var after = hold.Push(" more"); // after the decision pieces pass straight through
        Assert.Equal((HoldBackKind.Release, " more"), (after.Kind, after.Text));
    }

    [Fact]
    public void HoldBack_LeadingWhitespaceBeforeSentinel_IsIgnored()
    {
        var hold = new SentinelHoldBack();

        var decisions = new[] { hold.Push("  \n"), hold.Push("NO_ANSWER"), hold.Push(": none") };

        Assert.Equal(HoldBackKind.Pending, decisions[0].Kind);
        Assert.Equal(HoldBackKind.Pending, decisions[1].Kind);
        Assert.Equal(HoldBackKind.Sentinel, decisions[2].Kind);
    }

    [Fact]
    public void HoldBack_StreamEndsBeforeDecision_ReleasesOnComplete()
    {
        var hold = new SentinelHoldBack();
        Assert.Equal(HoldBackKind.Pending, hold.Push("NO").Kind);

        var end = hold.Complete();

        Assert.Equal((HoldBackKind.Release, "NO"), (end.Kind, end.Text));
    }

    [Fact]
    public void HoldBack_ArabicFirstPiece_ReleasesAtOnce()
    {
        var hold = new SentinelHoldBack();

        var decision = hold.Push("مرحبا");

        Assert.Equal((HoldBackKind.Release, "مرحبا"), (decision.Kind, decision.Text));
    }

    [Fact]
    public void HoldBack_EnglishFirstPiece_ReleasesAtOnce_AndKeepsTextOrder()
    {
        var hold = new SentinelHoldBack();

        var all = new[] { hold.Push("You"), hold.Push(" have"), hold.Push(" 25 days [1].") };

        Assert.Equal("You have 25 days [1].", Released(all));
        Assert.Equal(HoldBackKind.Release, all[0].Kind);
    }

    [Fact]
    public void HoldBack_SentinelFollowedByMoreText_StaysSentinel()
    {
        var hold = new SentinelHoldBack();

        Assert.Equal(HoldBackKind.Sentinel, hold.Push("NO_ANSWER [1]").Kind);
        var after = hold.Push(" more");
        Assert.Equal((HoldBackKind.Sentinel, string.Empty), (after.Kind, after.Text));
    }

    [Fact]
    public void HoldBack_OnlyWhitespaceThenEnd_ReleasesTheWhitespaceOnComplete()
    {
        var hold = new SentinelHoldBack();
        Assert.Equal(HoldBackKind.Pending, hold.Push("  ").Kind);

        var end = hold.Complete();

        Assert.Equal((HoldBackKind.Release, "  "), (end.Kind, end.Text));
    }

    [Fact]
    public void HoldBack_ToString_DoesNotPrintText()
    {
        Assert.DoesNotContain("SECRET", new HoldBackDecision(HoldBackKind.Release, "SECRET").ToString());
    }

    [Fact]
    public void HoldBack_LowerCaseSentinel_IsNotTheSentinel_AndIsReleasedInOrder()
    {
        var hold = new SentinelHoldBack();

        var all = new[] { hold.Push("no_"), hold.Push("answer") };

        Assert.Equal(HoldBackKind.Release, all[0].Kind); // the first character already diverges (case-sensitive)
        Assert.Equal("no_answer", Released(all));
    }

    [Theory]
    [InlineData(": لا توجد معلومات")]
    [InlineData(" [1]")]
    [InlineData(".")]
    [InlineData("\n")]
    public void HoldBack_SentinelFollowedByANonWordCharacter_IsTheSentinel(string next)
    {
        var hold = new SentinelHoldBack();
        Assert.Equal(HoldBackKind.Pending, hold.Push("NO_ANSWER").Kind);

        var decision = hold.Push(next);

        Assert.Equal((HoldBackKind.Sentinel, string.Empty), (decision.Kind, decision.Text));
    }

    [Theory]
    [InlineData("ING")]
    [InlineData("2")]
    [InlineData("_X")]
    [InlineData("ـ")] // a letter of any script continues the word
    public void HoldBack_SentinelContinuedByAWordCharacter_IsReleasedWithAllTheText(string next)
    {
        var hold = new SentinelHoldBack();
        Assert.Equal(HoldBackKind.Pending, hold.Push("NO_ANSWER").Kind);

        var decision = hold.Push(next);

        Assert.Equal((HoldBackKind.Release, "NO_ANSWER" + next), (decision.Kind, decision.Text));
    }

    [Theory]
    [InlineData("\u200B")]
    [InlineData("\uFEFF")]
    [InlineData("\u200E")]
    [InlineData("\u200F")]
    public void HoldBack_LeadingInvisibleMarkBeforeTheSentinel_IsIgnoredLikeWhitespace(string mark)
    {
        var hold = new SentinelHoldBack();

        Assert.Equal(HoldBackKind.Pending, hold.Push(mark).Kind);
        Assert.Equal(HoldBackKind.Pending, hold.Push("NO_").Kind);
        Assert.Equal(HoldBackKind.Pending, hold.Push("ANSWER").Kind);

        Assert.Equal(HoldBackKind.Sentinel, hold.Push(":").Kind);
    }

    [Theory]
    [InlineData("\u0301")] // combining acute accent
    [InlineData("\u20DD")]
    public void HoldBack_SentinelFollowedByACombiningMark_IsNotTheSentinel_AndIsReleasedWithAllTheText(string mark)
    {
        var hold = new SentinelHoldBack();
        Assert.Equal(HoldBackKind.Pending, hold.Push("NO_ANSWER").Kind);

        var decision = hold.Push(mark);

        Assert.Equal((HoldBackKind.Release, "NO_ANSWER" + mark), (decision.Kind, decision.Text));
    }

    [Fact]
    public void HoldBack_SentinelFollowedByAnEmoji_IsTheSentinel_EvenWhenTheEmojiIsSplitBetweenItsSurrogates()
    {
        var hold = new SentinelHoldBack();
        Assert.Equal(HoldBackKind.Pending, hold.Push("NO_ANSWER\uD83D").Kind); // half an emoji: undecided
        Assert.Equal(HoldBackKind.Sentinel, hold.Push("\uDE00").Kind);
    }

    [Fact]
    public void HoldBack_SentinelFollowedByAnAstralLetterSplitBetweenSurrogates_IsReleased()
    {
        var hold = new SentinelHoldBack();
        Assert.Equal(HoldBackKind.Pending, hold.Push("NO_ANSWER\uD835").Kind);

        Assert.Equal((HoldBackKind.Release, "NO_ANSWER\U0001D400"), (hold.Push("\uDC00").Kind, "NO_ANSWER\U0001D400"));
    }

    [Fact]
    public void HoldBack_SentinelThenTheEndOfTheStream_IsTheSentinel()
    {
        var hold = new SentinelHoldBack();
        Assert.Equal(HoldBackKind.Pending, hold.Push("  NO_ANSWER").Kind);

        Assert.Equal((HoldBackKind.Sentinel, string.Empty), (hold.Complete().Kind, hold.Complete().Text));
    }

    [Fact]
    public void HoldBack_AgreesWithIsNoAnswer_ForEverySplitOfTheSameReply()
    {
        foreach (var reply in new[]
        {
            "NO_ANSWER", " NO_ANSWER [1]", "NO_ANSWERING", "no_answer", "NO_ANSWER_2", "NO_ANS", "NO_ANSWER\u0627", "Yes [1]",
            "\u200BNO_ANSWER", "\uFEFF\u200E NO_ANSWER.", "NO_ANSWER\u0301", "NO_ANSWER\U0001F600", "NO_ANSWER\U0001D400", "\u200B\u200B",
        })
        {
            for (var split = 0; split <= reply.Length; split++)
            {
                var hold = new SentinelHoldBack();
                var kinds = new[] { hold.Push(reply[..split]), hold.Push(reply[split..]), hold.Complete() };
                var sentinel = kinds.Any(d => d.Kind == HoldBackKind.Sentinel);

                Assert.Equal(AnswerText.IsNoAnswer(reply), sentinel);
                Assert.Equal(sentinel ? string.Empty : reply, Released(kinds));
            }
        }
    }
}
