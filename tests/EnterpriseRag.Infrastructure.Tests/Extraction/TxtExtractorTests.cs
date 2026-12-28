using System.Text;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Shared.Options;
using static EnterpriseRag.Infrastructure.Tests.Extraction.ExtractionTestSupport;

namespace EnterpriseRag.Infrastructure.Tests.Extraction;

public sealed class TxtExtractorTests
{
    [Fact]
    public async Task Txt_Utf8WithBom_StripsBom_AndRoundTripsArabic()
    {
        const string text = "مرحبا بكم في النظام.\n\nStraße und Übergrößenträger.";
        var bytes = new byte[] { 0xEF, 0xBB, 0xBF }.Concat(Encoding.UTF8.GetBytes(text)).ToArray();

        var document = await ExtractAsync(bytes, DetectedFileType.Txt);

        var section = Assert.Single(document.Sections);
        Assert.Equal(text, section.Text);
        Assert.False(section.Text.StartsWith('\uFEFF'));
        Assert.Null(section.Page);
    }

    [Theory]
    [InlineData("")]
    [InlineData("  \r\n \t\n")]
    public async Task Txt_WithoutText_ThrowsNoText(string content) =>
        Assert.Equal(FailureReasonCodes.NoText, await FailureCodeAsync(Encoding.UTF8.GetBytes(content), DetectedFileType.Txt));

    [Fact]
    public async Task Txt_OverMaxExtractedBytes_ThrowsExtractionFailed()
    {
        var bytes = Encoding.UTF8.GetBytes(new string('a', 5000));
        var code = await FailureCodeAsync(bytes, DetectedFileType.Txt, new IngestionOptions { MaxExtractedBytes = 4096 });
        Assert.Equal(FailureReasonCodes.ExtractionFailed, code);
    }
}
