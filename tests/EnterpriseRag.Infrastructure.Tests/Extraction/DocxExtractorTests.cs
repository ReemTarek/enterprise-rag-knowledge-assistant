using System.IO.Compression;
using System.Text;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Infrastructure.Tests.Extraction.Builders;
using EnterpriseRag.Shared.Options;
using static EnterpriseRag.Infrastructure.Tests.Extraction.ExtractionTestSupport;

namespace EnterpriseRag.Infrastructure.Tests.Extraction;

public sealed class DocxExtractorTests
{
    [Fact]
    public async Task Docx_ExtractsParagraphsTablesAndHeadings()
    {
        var body = DocxBuilder.Paragraph("Intro before any heading.")
            + DocxBuilder.Paragraph("Leave Policy", "Heading1")
            + DocxBuilder.Paragraph("Employees get thirty days.")
            + DocxBuilder.Table(["Role", "Days"], ["Staff", "30"])
            + DocxBuilder.Paragraph("Sick Leave", "Heading2")
            + "<w:p><w:r><w:t>Line one</w:t><w:br/><w:t>line two</w:t><w:tab/><w:t>tabbed</w:t></w:r></w:p>";

        var document = await ExtractAsync(DocxBuilder.FromBody(body), DetectedFileType.Docx);

        Assert.Equal(3, document.Sections.Count);
        Assert.Null(document.Sections[0].Heading);
        Assert.Contains("Intro before any heading.", document.Sections[0].Text);
        Assert.Equal("Leave Policy", document.Sections[1].Heading);
        Assert.StartsWith("Leave Policy", document.Sections[1].Text);
        Assert.Contains("Employees get thirty days.", document.Sections[1].Text);
        Assert.Contains("Role", document.Sections[1].Text);
        Assert.Contains("Staff", document.Sections[1].Text);
        Assert.Equal("Sick Leave", document.Sections[2].Heading);
        Assert.Contains("Line one line two tabbed", document.Sections[2].Text);
        Assert.All(document.Sections, s => Assert.Null(s.Page));
    }

    [Fact]
    public async Task Docx_TitleStyleCountsAsHeading()
    {
        var document = await ExtractAsync(
            DocxBuilder.FromBody(DocxBuilder.Paragraph("Annual Report", "Title") + DocxBuilder.Paragraph("Body text.")), DetectedFileType.Docx);
        Assert.Equal("Annual Report", Assert.Single(document.Sections).Heading);
    }

    [Fact]
    public async Task Docx_ArabicRuns_AreInLogicalOrder()
    {
        var document = await ExtractAsync(
            DocxBuilder.FromBody(DocxBuilder.Runs("مرحبا", " ", "بالعالم", "،", " ", "أهلا")), DetectedFileType.Docx);
        Assert.Equal("مرحبا بالعالم، أهلا", AllText(document));
    }

    [Fact]
    public async Task Docx_GermanText_KeepsUmlautsAndEszett()
    {
        var document = await ExtractAsync(DocxBuilder.FromBody(DocxBuilder.Paragraph("Gro\u0308\u00DFe Übergrößenträger für Äpfel")), DetectedFileType.Docx);
        Assert.Equal("Größe Übergrößenträger für Äpfel", AllText(document));
    }

    [Fact]
    public async Task Docx_ImagesOnly_ThrowsNoText()
    {
        var body = "<w:p><w:r><w:drawing><wp:inline xmlns:wp=\"x\"/></w:drawing></w:r></w:p><w:p/>";
        Assert.Equal(FailureReasonCodes.NoText, await FailureCodeAsync(DocxBuilder.FromBody(body), DetectedFileType.Docx));
    }

    [Fact]
    public async Task Docx_MissingDocumentPart_OrNotAZip_ThrowsExtractionFailed()
    {
        Assert.Equal(FailureReasonCodes.ExtractionFailed, await FailureCodeAsync("not a zip at all"u8.ToArray(), DetectedFileType.Docx));
        var noPart = DocxBuilder.FromDocumentPart("<x/>", extra: null);
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            DocxBuilder.AddText(zip, "other.xml", "<a/>");
        }

        Assert.NotEmpty(noPart);
        Assert.Equal(FailureReasonCodes.ExtractionFailed, await FailureCodeAsync(ms.ToArray(), DetectedFileType.Docx));
    }

    [Fact]
    public async Task Docx_EntryInflatingPastCap_ThrowsExtractionFailed()
    {
        // About 5 MiB of valid, repetitive paragraphs compresses to a few KB; the cap is 1 MiB of real output.
        var bomb = DocxBuilder.Document(string.Concat(Enumerable.Repeat(DocxBuilder.Paragraph("repeat repeat repeat"), 120_000)));
        var zip = DocxBuilder.FromDocumentPart(bomb);
        Assert.True(zip.Length < 200_000, "fixture should be small on the wire");

        var options = new IngestionOptions { MaxExtractedBytes = 1024 * 1024 };
        Assert.Equal(FailureReasonCodes.ExtractionFailed, await FailureCodeAsync(zip, DetectedFileType.Docx, options));
    }

    [Fact]
    public async Task Docx_EntryWhoseDeclaredSizeLies_ThrowsExtractionFailed()
    {
        var bomb = DocxBuilder.Document(string.Concat(Enumerable.Repeat(DocxBuilder.Paragraph("repeat repeat repeat"), 120_000)));
        var lying = DocxBuilder.WithDeclaredUncompressedSize(DocxBuilder.FromDocumentPart(bomb), declared: 100);

        var options = new IngestionOptions { MaxExtractedBytes = 1024 * 1024 };
        Assert.Equal(FailureReasonCodes.ExtractionFailed, await FailureCodeAsync(lying, DetectedFileType.Docx, options));
    }

    [Fact]
    public async Task Docx_WithDoctypeAndExternalEntity_IsRejected_WithoutReadingTheFile()
    {
        const string marker = "SECRET-MARKER-9f3a";
        var path = Path.Combine(Path.GetTempPath(), $"xxe-{Guid.NewGuid():N}.txt");
        await File.WriteAllTextAsync(path, marker);
        try
        {
            var uri = new Uri(path).AbsoluteUri;
            var xml = $"<?xml version=\"1.0\"?><!DOCTYPE d [<!ENTITY x SYSTEM \"{uri}\">]><w:document xmlns:w=\"{DocxBuilder.WordNs}\"><w:body><w:p><w:r><w:t>&x;</w:t></w:r></w:p></w:body></w:document>";
            var zip = DocxBuilder.FromDocumentPart(xml);

            // Hold the file exclusively: an attempt to resolve the entity would fail with an IOException instead of a
            // clean DOCTYPE rejection, and a successful read would surface the marker.
            using var hold = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.None);
            var ex = await Assert.ThrowsAsync<DocumentProcessingException>(() => ExtractAsync(zip, DetectedFileType.Docx));

            Assert.Equal(FailureReasonCodes.ExtractionFailed, ex.ReasonCode);
            Assert.DoesNotContain(marker, ex.ToString());
            Assert.DoesNotContain(path, ex.ToString());
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public async Task Docx_WithInternalEntityExpansion_IsRejected()
    {
        var xml = $"<?xml version=\"1.0\"?><!DOCTYPE d [<!ENTITY a \"aaaaaaaaaa\"><!ENTITY b \"&a;&a;&a;&a;&a;&a;&a;&a;&a;&a;\">]><w:document xmlns:w=\"{DocxBuilder.WordNs}\"><w:body><w:p><w:r><w:t>&b;</w:t></w:r></w:p></w:body></w:document>";
        Assert.Equal(FailureReasonCodes.ExtractionFailed, await FailureCodeAsync(DocxBuilder.FromDocumentPart(xml), DetectedFileType.Docx));
    }

    [Fact]
    public async Task Docx_MalformedXml_ThrowsExtractionFailed_WithoutLeakingText()
    {
        var xml = $"<w:document xmlns:w=\"{DocxBuilder.WordNs}\"><w:body><w:p><w:r><w:t>CONFIDENTIAL-TEXT</w:t></w:r>";
        var ex = await Assert.ThrowsAsync<DocumentProcessingException>(() => ExtractAsync(DocxBuilder.FromDocumentPart(xml), DetectedFileType.Docx));
        Assert.Equal(FailureReasonCodes.ExtractionFailed, ex.ReasonCode);
        Assert.DoesNotContain("CONFIDENTIAL", ex.ToString());
    }

    [Fact]
    public async Task Docx_AlternateContentFallback_IsNotExtractedTwice()
    {
        var body = "<w:p><w:r><mc:AlternateContent xmlns:mc=\"http://schemas.openxmlformats.org/markup-compatibility/2006\">"
            + "<mc:Choice Requires=\"wps\"><w:t>boxed text</w:t></mc:Choice><mc:Fallback><w:t>boxed text</w:t></mc:Fallback>"
            + "</mc:AlternateContent></w:r></w:p>";
        Assert.Equal("boxed text", AllText(await ExtractAsync(DocxBuilder.FromBody(body), DetectedFileType.Docx)));
    }
}
