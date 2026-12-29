using System.Text;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Infrastructure.Extraction;
using EnterpriseRag.Infrastructure.Tests.Extraction.Builders;
using EnterpriseRag.Shared.Options;
using static EnterpriseRag.Infrastructure.Tests.Extraction.ExtractionTestSupport;

namespace EnterpriseRag.Infrastructure.Tests.Extraction;

public sealed class DocumentProcessorTests
{
    [Fact]
    public async Task Processor_UnknownType_ThrowsExtractionFailed() =>
        Assert.Equal(FailureReasonCodes.ExtractionFailed, await FailureCodeAsync([1, 2, 3], (DetectedFileType)99));

    [Fact]
    public async Task Processor_NormalizesSections()
    {
        var document = await ExtractAsync(Encoding.UTF8.GetBytes("كتـــاب   Verwal-\ntung\r\n\r\n\r\nStraße"), DetectedFileType.Txt);
        Assert.Equal("كتاب Verwaltung\n\nStraße", AllText(document));
    }

    [Fact]
    public async Task Extraction_ErrorMessagesNeverContainDocumentText()
    {
        const string marker = "TOP-SECRET-PAYLOAD";
        var docx = DocxBuilder.FromDocumentPart($"<w:document xmlns:w=\"{DocxBuilder.WordNs}\"><w:body><w:p><w:r><w:t>{marker}</w:t></w:r></w:p></w:body>"); // unclosed
        var pdf = PdfBuilder.Build(marker);
        var truncatedPdf = pdf[..(pdf.Length - 120)];
        var tooLargeTxt = Encoding.UTF8.GetBytes(marker + new string('x', 3000));

        foreach (var (bytes, type) in new[] { (docx, DetectedFileType.Docx), (truncatedPdf, DetectedFileType.Pdf), (tooLargeTxt, DetectedFileType.Txt) })
        {
            var ex = await Assert.ThrowsAsync<DocumentProcessingException>(
                () => ExtractAsync(bytes, type, new IngestionOptions { MaxExtractedBytes = 2048 }));
            Assert.DoesNotContain(marker, ex.ToString());
            Assert.Equal(ex.ReasonCode, ex.Message);
        }
    }

    [Fact]
    public async Task Processor_WhenExtractionExceedsTimeout_ThrowsExtractionFailed()
    {
        using var blocking = new BlockingStream();
        var processor = Processor(new IngestionOptions { ExtractionTimeoutSeconds = 1 });

        var started = DateTime.UtcNow;
        var ex = await Assert.ThrowsAsync<DocumentProcessingException>(() => processor.ExtractAsync(blocking, DetectedFileType.Txt, CancellationToken.None));

        Assert.Equal(FailureReasonCodes.ExtractionFailed, ex.ReasonCode);
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task Processor_WhenCallerCancels_ThrowsOperationCanceled_NotAFailureCode()
    {
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Processor().ExtractAsync(new MemoryStream("text"u8.ToArray()), DetectedFileType.Txt, cts.Token));
    }

    [Fact]
    public async Task Processor_DoesNotTouchTheNetwork_ForExternalReferencesInDocx()
    {
        // A DOCX part referencing a remote DTD must be rejected at the DOCTYPE, before any resolution (no resolver is set).
        var xml = $"<?xml version=\"1.0\"?><!DOCTYPE d SYSTEM \"http://127.0.0.1:1/evil.dtd\"><w:document xmlns:w=\"{DocxBuilder.WordNs}\"><w:body/></w:document>";
        var started = DateTime.UtcNow;
        Assert.Equal(FailureReasonCodes.ExtractionFailed, await FailureCodeAsync(DocxBuilder.FromDocumentPart(xml), DetectedFileType.Docx));
        Assert.True(DateTime.UtcNow - started < TimeSpan.FromSeconds(5));
    }

    /// <summary>A stream whose reads block (until disposed), like a hung storage backend.</summary>
    private sealed class BlockingStream : Stream
    {
        private readonly ManualResetEventSlim _released = new();

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count)
        {
            _released.Wait(TimeSpan.FromSeconds(30));
            return 0;
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _released.Set();
            }

            base.Dispose(disposing);
        }
    }
}
