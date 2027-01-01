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

        Assert.Equal([HoldBackKind.Pending, HoldBackKind.Pending, HoldBackKind.Sentinel], decisions.Select(d => d.Kind));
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

        var decisions = new[] { hold.Push("  \n"), hold.Push("NO_ANSWER") };

        Assert.Equal(HoldBackKind.Pending, decisions[0].Kind);
        Assert.Equal(HoldBackKind.Sentinel, decisions[1].Kind);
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
}
