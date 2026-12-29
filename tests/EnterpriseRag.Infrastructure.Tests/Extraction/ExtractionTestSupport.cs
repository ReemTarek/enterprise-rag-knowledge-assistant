using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Rag;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Infrastructure.Extraction;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Infrastructure.Tests.Extraction;

internal static class ExtractionTestSupport
{
    public static DocumentProcessor Processor(IngestionOptions? options = null) => new(options ?? new IngestionOptions());

    public static Task<ExtractedDocument> ExtractAsync(byte[] bytes, DetectedFileType type, IngestionOptions? options = null) =>
        Processor(options).ExtractAsync(new MemoryStream(bytes), type, CancellationToken.None);

    public static async Task<string> FailureCodeAsync(byte[] bytes, DetectedFileType type, IngestionOptions? options = null)
    {
        var ex = await Assert.ThrowsAsync<DocumentProcessingException>(() => ExtractAsync(bytes, type, options));
        Assert.Equal(ex.ReasonCode, ex.Message);
        Assert.Null(ex.InnerException);
        return ex.ReasonCode;
    }

    public static string AllText(ExtractedDocument document) => string.Join("\n\n", document.Sections.Select(s => s.Text));
}
