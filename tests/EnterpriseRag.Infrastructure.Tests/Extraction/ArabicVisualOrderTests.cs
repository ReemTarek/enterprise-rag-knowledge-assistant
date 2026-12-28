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
}
