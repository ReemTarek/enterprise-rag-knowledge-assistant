using System.Text;
using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Infrastructure;
using EnterpriseRag.Infrastructure.Extraction;
using EnterpriseRag.Infrastructure.Tests.Extraction.Builders;
using EnterpriseRag.Shared.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using static EnterpriseRag.Infrastructure.Tests.Extraction.ExtractionTestSupport;

namespace EnterpriseRag.Infrastructure.Tests.Extraction;

/// <summary>Caps, cancellation, encryption and registration of the extraction stack (Task 5 review follow-ups).</summary>
public sealed class ExtractionLimitsTests
{
    [Fact]
    public async Task Pdf_ExtractedCharacterCap_FailsEvenWhenTheFileIsWithinTheByteCap()
    {
        var bytes = PdfBuilder.Build(string.Join(' ', Enumerable.Range(0, 300).Select(i => $"word{i:D3}"))); // about 2,400 chars
        var cap = bytes.Length + 16;
        var text = AllText(await ExtractAsync(bytes, DetectedFileType.Pdf, new IngestionOptions { MaxExtractedBytes = 100_000 }));
        Assert.True(text.Length * sizeof(char) > cap, "fixture must exceed the cap through its characters, not its file size");

        Assert.Equal(FailureReasonCodes.ExtractionFailed, await FailureCodeAsync(bytes, DetectedFileType.Pdf, new IngestionOptions { MaxExtractedBytes = cap }));
    }

    [Fact]
    public async Task Docx_ExtractedCharacterCap_FailsEvenWhenThePartIsWithinTheByteCap()
    {
        var zip = DocxBuilder.FromBody(DocxBuilder.Paragraph(new string('a', 600_000)));
        const long cap = 1_000_000; // xml part is about 600 KB (inside the cap); 600k chars * 2 bytes is not

        Assert.Equal(FailureReasonCodes.ExtractionFailed, await FailureCodeAsync(zip, DetectedFileType.Docx, new IngestionOptions { MaxExtractedBytes = cap }));
        Assert.Equal(600_000, AllText(await ExtractAsync(zip, DetectedFileType.Docx, new IngestionOptions { MaxExtractedBytes = 2_000_000 })).Length);
    }

    [Fact]
    public async Task SeekableStreamLongerThanTheCap_FailsBeforeParsing_AndExactCapIsAllowed()
    {
        var zip = DocxBuilder.FromBody(DocxBuilder.Paragraph("small body"));

        // MemoryStream is seekable: the length cap in ExtractionStreams.Seekable applies.
        var exact = new IngestionOptions { MaxExtractedBytes = zip.Length };
        Assert.Equal("small body", AllText(await ExtractAsync(zip, DetectedFileType.Docx, exact)));

        var oneLess = new IngestionOptions { MaxExtractedBytes = zip.Length - 1 };
        Assert.Equal(FailureReasonCodes.ExtractionFailed, await FailureCodeAsync(zip, DetectedFileType.Docx, oneLess));
    }

    [Fact]
    public async Task NonSeekableStream_IsBufferedUpToTheCapOnly()
    {
        var zip = DocxBuilder.FromBody(DocxBuilder.Paragraph("small body"));

        var exact = new IngestionOptions { MaxExtractedBytes = zip.Length };
        var ok = await Processor(exact).ExtractAsync(new ForwardOnlyStream(zip), DetectedFileType.Docx, CancellationToken.None);
        Assert.Equal("small body", AllText(ok));

        var oneLess = new IngestionOptions { MaxExtractedBytes = zip.Length - 1 };
        var ex = await Assert.ThrowsAsync<DocumentProcessingException>(
            () => Processor(oneLess).ExtractAsync(new ForwardOnlyStream(zip), DetectedFileType.Docx, CancellationToken.None));
        Assert.Equal(FailureReasonCodes.ExtractionFailed, ex.ReasonCode);
    }

    [Fact]
    public async Task PdfByteCap_ExactSizeIsAllowed_OneByteLessFails()
    {
        var bytes = PdfBuilder.Build("page one");
        Assert.Equal("page one", AllText(await ExtractAsync(bytes, DetectedFileType.Pdf, new IngestionOptions { MaxExtractedBytes = bytes.Length })));
        Assert.Equal(FailureReasonCodes.ExtractionFailed, await FailureCodeAsync(bytes, DetectedFileType.Pdf, new IngestionOptions { MaxExtractedBytes = bytes.Length - 1 }));
    }

    [Fact]
    public async Task Cancellation_WhileExtractionIsInFlight_SurfacesAsOperationCanceled_NotExtractionFailed()
    {
        using var blocking = new CancellableBlockingStream();
        using var cts = new CancellationTokenSource();

        var pending = Processor().ExtractAsync(blocking, DetectedFileType.Txt, cts.Token);
        await blocking.ReadStarted.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(pending.IsCompleted);

        await cts.CancelAsync();

        var ex = await Record.ExceptionAsync(() => pending);
        Assert.IsNotType<DocumentProcessingException>(ex);
        Assert.IsAssignableFrom<OperationCanceledException>(ex);
    }

    [Fact]
    public async Task Pdf_RequiringAPassword_IsRejectedAsExtractionFailed_WithoutLeakingText()
    {
        var bytes = PdfBuilder.Build(encrypted: true, "CONFIDENTIAL-PAYLOAD");
        Assert.Contains("/Encrypt", Encoding.Latin1.GetString(bytes));

        var ex = await Assert.ThrowsAsync<DocumentProcessingException>(() => ExtractAsync(bytes, DetectedFileType.Pdf));
        Assert.Equal(FailureReasonCodes.ExtractionFailed, ex.ReasonCode);
        Assert.DoesNotContain("CONFIDENTIAL", ex.ToString());
    }

    [Fact]
    public async Task Docx_FallbackBranch_IsSkipped_AndTextAroundItIsKept()
    {
        const string mc = "http://schemas.openxmlformats.org/markup-compatibility/2006";
        // Text that exists ONLY in a Fallback is not extracted (the Choice is the source of truth), text before and after is.
        var body = $"<w:p><w:r><w:t>before </w:t></w:r><mc:AlternateContent xmlns:mc=\"{mc}\"><mc:Choice Requires=\"x\"><w:r><w:t>choice </w:t></w:r></mc:Choice>"
            + "<mc:Fallback><w:r><w:t>FALLBACK-ONLY </w:t></w:r></mc:Fallback></mc:AlternateContent><w:r><w:t>after</w:t></w:r></w:p>"
            + DocxBuilder.Paragraph("next paragraph");

        var text = AllText(await ExtractAsync(DocxBuilder.FromBody(body), DetectedFileType.Docx));

        Assert.DoesNotContain("FALLBACK-ONLY", text);
        Assert.Contains("before", text);
        Assert.Contains("choice", text);
        Assert.Contains("after", text);
        Assert.Contains("next paragraph", text); // the depth counter went back to zero
    }

    [Fact]
    public async Task Docx_EmptyFallbackElement_DoesNotSwallowFollowingText()
    {
        const string mc = "http://schemas.openxmlformats.org/markup-compatibility/2006";
        var body = $"<w:p><mc:AlternateContent xmlns:mc=\"{mc}\"><mc:Choice Requires=\"x\"><w:r><w:t>kept </w:t></w:r></mc:Choice><mc:Fallback/></mc:AlternateContent><w:r><w:t>tail</w:t></w:r></w:p>";
        Assert.Equal("kept tail", AllText(await ExtractAsync(DocxBuilder.FromBody(body), DetectedFileType.Docx)));
    }

    [Fact]
    public void AddDocumentExtraction_RegistersTheProcessor_WithBoundOptions()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Ingestion:MaxPages"] = "7",
            ["Ingestion:ExtractionTimeoutSeconds"] = "9",
        }).Build();

        using var provider = new ServiceCollection().AddDocumentExtraction(config).BuildServiceProvider();

        Assert.IsType<DocumentProcessor>(provider.GetRequiredService<IDocumentProcessor>());
        var options = provider.GetRequiredService<IngestionOptions>();
        Assert.Equal(7, options.MaxPages);
        Assert.Equal(9, options.ExtractionTimeoutSeconds);
        Assert.Same(options, provider.GetRequiredService<IngestionOptions>());
        Assert.Same(provider.GetRequiredService<IDocumentProcessor>(), provider.GetRequiredService<IDocumentProcessor>());
    }

    [Fact]
    public void AddDocumentExtraction_RejectsInvalidOptions_AtResolution()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["Ingestion:MaxPages"] = "0" }).Build();
        using var provider = new ServiceCollection().AddDocumentExtraction(config).BuildServiceProvider();

        Assert.ThrowsAny<Exception>(() => provider.GetRequiredService<IDocumentProcessor>());
    }

    private sealed class ForwardOnlyStream(byte[] bytes) : Stream
    {
        private readonly MemoryStream _inner = new(bytes);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => _inner.Read(buffer, offset, count);
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CancellableBlockingStream : Stream
    {
        private readonly ManualResetEventSlim _released = new();
        private readonly TaskCompletionSource _readStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task ReadStarted => _readStarted.Task;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            _readStarted.TrySetResult();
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
