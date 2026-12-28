using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Rag;
using EnterpriseRag.Shared.Options;
using UglyToad.PdfPig;
using UglyToad.PdfPig.DocumentLayoutAnalysis.TextExtractor;

namespace EnterpriseRag.Infrastructure.Extraction;

/// <summary>PDF text through PdfPig, page by page (<c>Page</c> is 1-based). Encrypted, corrupt or oversize files throw.</summary>
internal static class PdfTextExtractor
{
    public static List<ExtractedSection> Extract(Stream content, IngestionOptions options, CancellationToken ct)
    {
        var bytes = ExtractionStreams.ReadAll(content, options.MaxExtractedBytes, ct);
        var parsing = new ParsingOptions { UseLenientParsing = true, SkipMissingFonts = true, ClipPaths = false };

        using var document = PdfDocument.Open(bytes, parsing);
        if (document.NumberOfPages > options.MaxPages)
        {
            throw new DocumentProcessingException(FailureReasonCodes.ExtractionFailed);
        }

        var sections = new List<ExtractedSection>();
        long textChars = 0;
        for (var number = 1; number <= document.NumberOfPages; number++)
        {
            ct.ThrowIfCancellationRequested();
            var page = document.GetPage(number);
            var text = ArabicVisualOrder.Fix(ContentOrderTextExtractor.GetText(page));
            textChars += text.Length;
            if (textChars * sizeof(char) > options.MaxExtractedBytes)
            {
                throw new DocumentProcessingException(FailureReasonCodes.ExtractionFailed);
            }

            if (!string.IsNullOrWhiteSpace(text))
            {
                sections.Add(new ExtractedSection(text, number, Heading: null));
            }
        }

        return sections;
    }
}
