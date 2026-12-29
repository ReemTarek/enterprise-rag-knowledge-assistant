using System.Text;
using EnterpriseRag.Application.Rag;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Infrastructure.Extraction;

internal static class TxtTextExtractor
{
    private static readonly UTF8Encoding Utf8 = new(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    public static List<ExtractedSection> Extract(Stream content, IngestionOptions options, CancellationToken ct)
    {
        var bytes = ExtractionStreams.ReadAll(content, options.MaxExtractedBytes, ct);
        var span = bytes.AsSpan();
        if (span.StartsWith(Utf8.Preamble))
        {
            span = span[Utf8.Preamble.Length..];
        }

        return [new ExtractedSection(Utf8.GetString(span), Page: null, Heading: null)];
    }
}
