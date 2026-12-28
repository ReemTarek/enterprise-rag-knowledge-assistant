using EnterpriseRag.Application.Rag;
using EnterpriseRag.Domain.Documents;

namespace EnterpriseRag.Application.Abstractions;

/// <summary>
/// Extracts normalized text from a stored document. Throws <see cref="Common.DocumentProcessingException"/> with a safe
/// reason code (<c>no_text</c>, <c>extraction_failed</c>) for any file it cannot read; the message never carries document
/// text. Cancellation by the caller surfaces as <see cref="OperationCanceledException"/>.
/// </summary>
public interface IDocumentProcessor
{
    Task<ExtractedDocument> ExtractAsync(Stream content, DetectedFileType type, CancellationToken ct);
}
