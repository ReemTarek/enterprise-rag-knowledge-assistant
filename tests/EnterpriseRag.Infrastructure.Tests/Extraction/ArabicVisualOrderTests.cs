using EnterpriseRag.Infrastructure.Extraction;

namespace EnterpriseRag.Infrastructure.Tests.Extraction;

public sealed class ArabicVisualOrderTests
{
    [Fact]
    public void Fix_ReversesVisualOrderPresentationFormLines()
    {
        // "الحمد لله" drawn left-to-right as presentation forms: ﻪﻠﻟ ﺪﻤﺤﻟا
        Assert.Equal("\uFE8D\uFEDF\uFEA3\uFEE4\uFEA9 \uFEDF\uFEE0\uFEEA",
            ArabicVisualOrder.Fix("\uFEEA\uFEE0\uFEDF \uFEA9\uFEE4\uFEA3\uFEDF\uFE8D"));
    }

    [Fact]
    public void Fix_KeepsLatinAndDigitRunsInReadingOrder()
    {
        // Visual stream: a Latin run ("Annual Leave 2026", spaces inside) is already drawn left-to-right and must stay so.
        var visual = "\uFEEA\uFEE0\uFEDF \uFEE2 Annual Leave 2026";
        Assert.Equal("Annual Leave 2026 \uFEE2 \uFEDF\uFEE0\uFEEA", ArabicVisualOrder.Fix(visual));
    }

    [Fact]
    public void Fix_KeepsSeparateLatinRunsApart_WhenArabicSitsBetweenThem()
    {
        var visual = "\uFEEA\uFEE0\uFEDF 15 \uFEE2 Annual Leave";
        Assert.Equal("Annual Leave \uFEE2 15 \uFEDF\uFEE0\uFEEA", ArabicVisualOrder.Fix(visual));
    }

    [Fact]
    public void Fix_LeavesLogicalOrderBaseLettersAlone()
    {
        const string logical = "مرحبا بكم في النظام";
        Assert.Equal(logical, ArabicVisualOrder.Fix(logical));
    }

    [Fact]
    public void Fix_LeavesLatinAndGermanTextAlone()
    {
        const string text = "Straße Übergrößenträger\nSecond line";
        Assert.Equal(text, ArabicVisualOrder.Fix(text));
    }

    [Fact]
    public void Fix_WorksLineByLine()
    {
        var result = ArabicVisualOrder.Fix("\uFEEA\uFEE0\uFEDF\nabc");
        Assert.Equal("\uFEDF\uFEE0\uFEEA\nabc", result);
    }

    [Fact]
    public void Fix_KeepsExtendedArabicIndicDigitsInReadingOrder()
    {
        // Persian/Urdu digits U+06F0-06F9 are LTR numbers: visual stream "۱۲۳" is already in reading order.
        var visual = "\uFEEA\uFEE0\uFEDF \u06F1\u06F2\u06F3 \uFEE2";
        Assert.Equal("\uFEE2 \u06F1\u06F2\u06F3 \uFEDF\uFEE0\uFEEA", ArabicVisualOrder.Fix(visual));
    }

    [Theory]
    [InlineData("\u06F0", "\u06F0")]
    [InlineData("\u06F9", "\u06F9")]
    public void Fix_TreatsEveryExtendedDigitAsLtr(string digit, string expected)
    {
        var result = ArabicVisualOrder.Fix("\uFEEA\uFEE0 " + digit + digit);
        Assert.Equal(expected + expected + " \uFEE0\uFEEA", result);
    }

    [Fact]
    public void Fix_MirrorsBracketsWhenReversing()
    {
        // Visual "( ... ) ..." of the logical "... (...)": the parentheses swap places and glyph direction.
        Assert.Equal("\uFEE2 (\uFEDF\uFEE0\uFEEA)", ArabicVisualOrder.Fix("(\uFEEA\uFEE0\uFEDF) \uFEE2"));
        Assert.Equal("\uFEE2 [\uFEDF] {\uFEE0} <\uFEEA>", ArabicVisualOrder.Fix("<\uFEEA> {\uFEE0} [\uFEDF] \uFEE2"));
    }

    [Fact]
    public void Fix_MirrorsBracketsAroundLatinRuns_AndKeepsTheRunOrder()
    {
        // Logical "ﻢ (Annual Leave) ﻪ": visual left-to-right is "ﻪ (Annual Leave) ﻢ".
        Assert.Equal("\uFEE2 (Annual Leave) \uFEEA", ArabicVisualOrder.Fix("\uFEEA (Annual Leave) \uFEE2"));
    }

    [Fact]
    public void Fix_DoesNotMirrorBrackets_OnLinesThatAreNotReversed()
    {
        const string logical = "مرحبا (بكم) [في] {النظام} <نعم>";
        Assert.Equal(logical, ArabicVisualOrder.Fix(logical));
        Assert.Equal("f(x) [y]\n\uFEDF\uFEE0\uFEEA", ArabicVisualOrder.Fix("f(x) [y]\n\uFEEA\uFEE0\uFEDF"));
    }
}
