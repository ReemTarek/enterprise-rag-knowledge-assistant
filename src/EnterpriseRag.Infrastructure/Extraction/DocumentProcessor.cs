using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Rag;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Infrastructure.Extraction;

/// <summary>
/// Turns a stored PDF, DOCX or TXT into normalized text sections. Safety rules: the whole job (including reading the
/// stream) runs on a pool thread bounded by <see cref="IngestionOptions.ExtractionTimeoutSeconds"/>; every byte read or
/// inflated is capped by <see cref="IngestionOptions.MaxExtractedBytes"/>; pages by <see cref="IngestionOptions.MaxPages"/>;
/// DOCX XML is read with DTDs prohibited and no resolver; nothing opens a network connection. Every failure becomes a
/// <see cref="DocumentProcessingException"/> carrying only a reason code. The real sandbox is the Worker container
/// (non-root, read-only root filesystem, no published ports) - a .NET timeout cannot kill a runaway parser thread, it
/// only releases the job and cooperative checks stop the parser at the next page or paragraph.
/// </summary>
public sealed class DocumentProcessor(IngestionOptions options) : IDocumentProcessor
{
    public async Task<ExtractedDocument> ExtractAsync(Stream content, DetectedFileType type, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        ct.ThrowIfCancellationRequested();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(TimeSpan.FromSeconds(options.ExtractionTimeoutSeconds));

        try
        {
            var job = Task.Run(() => Extract(content, type, timeout.Token), CancellationToken.None);
            var raw = await job.WaitAsync(timeout.Token).ConfigureAwait(false);
            return Finish(raw);
        }
        catch (DocumentProcessingException)
        {
            throw;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // the host is shutting down: not a document failure
        }
        catch (OperationCanceledException)
        {
            throw new DocumentProcessingException(FailureReasonCodes.ExtractionFailed); // timeout
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            // Parser messages can embed fragments of the document: swallow them, keep only the code.
            throw new DocumentProcessingException(FailureReasonCodes.ExtractionFailed);
        }
    }

    private List<ExtractedSection> Extract(Stream content, DetectedFileType type, CancellationToken ct) =>
        type switch
        {
            DetectedFileType.Txt => TxtTextExtractor.Extract(content, options, ct),
            DetectedFileType.Docx => DocxTextExtractor.Extract(content, options, ct),
            DetectedFileType.Pdf => PdfTextExtractor.Extract(content, options, ct),
            _ => throw new DocumentProcessingException(FailureReasonCodes.ExtractionFailed),
        };

    private static ExtractedDocument Finish(List<ExtractedSection> raw)
    {
        var sections = new List<ExtractedSection>(raw.Count);
        foreach (var section in raw)
        {
            var text = TextNormalizer.Normalize(section.Text);
            if (text.Length > 0)
            {
                sections.Add(section with { Text = text, Heading = NormalizeHeading(section.Heading) });
            }
        }

        if (sections.Count == 0)
        {
            throw new DocumentProcessingException(FailureReasonCodes.NoText);
        }

        return new ExtractedDocument(sections);
    }

    private static string? NormalizeHeading(string? heading)
    {
        if (heading is null)
        {
            return null;
        }

        var normalized = TextNormalizer.Normalize(heading).Replace("\n\n", " ");
        return normalized.Length == 0 ? null : normalized;
    }
}
