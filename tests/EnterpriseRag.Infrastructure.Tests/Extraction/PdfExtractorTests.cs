using EnterpriseRag.Application.Common;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Infrastructure.Tests.Extraction.Builders;
using EnterpriseRag.Shared.Options;
using static EnterpriseRag.Infrastructure.Tests.Extraction.ExtractionTestSupport;

namespace EnterpriseRag.Infrastructure.Tests.Extraction;

/// <summary>
/// Fixture <c>Fixtures/arabic-sample.pdf</c> (about 20 KB, committed) was produced with headless Microsoft Edge
/// (<c>msedge --headless=new --no-pdf-header-footer --print-to-pdf=arabic.pdf page.html</c>) from an HTML page with
/// <c>dir="rtl"</c> and Noto Sans Arabic Regular (SIL OFL 1.1, notofonts/notofonts.github.io, hinted/ttf) loaded through
/// <c>@font-face</c>, and Noto Sans Regular (Latin, same licence) listed first in <c>font-family</c> so no system font (Times New Roman,
/// Arial) ends up in the file: the PDF embeds only the two Noto subsets (<c>NotoSans-Regular</c>, <c>NotoSansArabic-Regular</c>), see
/// <c>Fixtures/FONT-LICENSE.md</c>. Skia/PDF embeds subsets with shaped glyphs, like a browser or print export in practice.
/// Paragraphs: (1) مرحبا بكم في نظام المعرفة للمؤسسات. (2) سياسة الإجازات السنوية: يحق لكل موظف ثلاثون يوما من الإجازة؟
/// (3) اللغة العَرَبِيَّة جميلة. (4) الحمد لله ولكل عمل علم وكل حكم لهم. (5) Annual Leave 2026 وثيقة رقم 15 للموظفين.
/// </summary>
public sealed class PdfExtractorTests
{
    private static byte[] ArabicFixture() => File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "Extraction", "Fixtures", "arabic-sample.pdf"));

    [Fact]
    public async Task Pdf_TextPdf_ExtractsPerPageWithPageNumbers()
    {
        var bytes = PdfBuilder.Build("First page (alpha) text", "Second page beta text");

        var document = await ExtractAsync(bytes, DetectedFileType.Pdf);

        Assert.Equal(2, document.Sections.Count);
        Assert.Equal(1, document.Sections[0].Page);
        Assert.Equal(2, document.Sections[1].Page);
        Assert.Equal("First page (alpha) text", document.Sections[0].Text);
        Assert.Equal("Second page beta text", document.Sections[1].Text);
        Assert.All(document.Sections, s => Assert.Null(s.Heading));
    }

    [Fact]
    public async Task Pdf_PageWithoutText_IsSkipped_ButPageNumbersStayAbsolute()
    {
        var document = await ExtractAsync(PdfBuilder.Build("page one", null, "page three"), DetectedFileType.Pdf);
        Assert.Equal([1, 3], document.Sections.Select(s => s.Page));
    }

    [Fact]
    public async Task Pdf_GermanText_KeepsUmlautsAndEszett()
    {
        var document = await ExtractAsync(PdfBuilder.Build("Straße Übergrößenträger für Äpfel, Öl und Müsli"), DetectedFileType.Pdf);
        Assert.Equal("Straße Übergrößenträger für Äpfel, Öl und Müsli", AllText(document));
    }

    [Fact]
    public async Task Pdf_WithoutTextLayer_ThrowsNoText() =>
        Assert.Equal(FailureReasonCodes.NoText, await FailureCodeAsync(PdfBuilder.Build(null, null), DetectedFileType.Pdf));

    [Fact]
    public async Task Pdf_TruncatedBytes_ThrowsExtractionFailed()
    {
        var bytes = PdfBuilder.Build("some text on a page that will be cut");
        var truncated = bytes[..(bytes.Length / 2)];
        Assert.Equal(FailureReasonCodes.ExtractionFailed, await FailureCodeAsync(truncated, DetectedFileType.Pdf));
    }

    [Fact]
    public async Task Pdf_GarbageWithPdfMagic_ThrowsExtractionFailed() =>
        Assert.Equal(FailureReasonCodes.ExtractionFailed, await FailureCodeAsync("%PDF-1.7\nthis is not a pdf body"u8.ToArray(), DetectedFileType.Pdf));

    [Fact]
    public async Task Pdf_OverMaxPages_ThrowsExtractionFailed()
    {
        var bytes = PdfBuilder.Build("a", "b", "c");
        Assert.Equal(FailureReasonCodes.ExtractionFailed, await FailureCodeAsync(bytes, DetectedFileType.Pdf, new IngestionOptions { MaxPages = 2 }));
        Assert.Equal(3, (await ExtractAsync(bytes, DetectedFileType.Pdf, new IngestionOptions { MaxPages = 3 })).Sections.Count);
    }

    [Fact]
    public async Task Pdf_LargerThanMaxExtractedBytes_ThrowsExtractionFailed()
    {
        var bytes = PdfBuilder.Build("page one");
        Assert.Equal(FailureReasonCodes.ExtractionFailed, await FailureCodeAsync(bytes, DetectedFileType.Pdf, new IngestionOptions { MaxExtractedBytes = 100 }));
    }

    /// <summary>
    /// Pin for the Arabic risk named in the Phase 4 spec. Measured with PdfPig 0.1.16 on this fixture:
    /// (a) PdfPig returns the text in VISUAL order (every line reversed, presentation forms U+FExx), so
    /// a run-reversal pass is applied (<c>ArabicVisualOrder</c>) and this test
    /// pins the restored logical order; (b) Skia draws dots and some marks as separate glyphs without a ToUnicode entry, so
    /// DOTTED letters (ب ت ث ج خ ذ ز ش ض ظ غ ف ق ن ي ة) can be lost or degraded (ب comes back as the dotless U+066E):
    /// dotted words are NOT reliably recovered from this producer. Undotted words are exact, so they are what is pinned.
    /// Latin text and digits inside Arabic lines keep their order. Word-produced PDFs were not available to measure.
    /// </summary>
    [Fact]
    public async Task Pdf_ArabicSample_ContainsExpectedWords_AfterNormalization()
    {
        var document = await ExtractAsync(ArabicFixture(), DetectedFileType.Pdf);
        var text = AllText(document);

        Assert.Contains("الحمد لله ولكل عمل علم وكل حكم لهم.", text); // logical order, undotted words exact
        Assert.Contains("Annual Leave 2026", text);
        Assert.DoesNotContain('\0', text);
        Assert.DoesNotContain(text, c => c is >= '\uFB50' and <= '\uFDFF' or >= '\uFE70' and <= '\uFEFF'); // folded to base letters
        Assert.All(document.Sections, s => Assert.Equal(1, s.Page));
    }
}
