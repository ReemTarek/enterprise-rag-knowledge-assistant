using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Rag;
using EnterpriseRag.Infrastructure.Storage;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Infrastructure.Extraction;

/// <summary>
/// DOCX text from <c>word/document.xml</c>. The part is inflated through <see cref="ZipEntryReader.OpenBounded"/> (a cap on
/// the bytes really produced, never on the declared size) and parsed by <see cref="XmlReader"/> with DTDs prohibited and no
/// resolver, so DOCTYPE, external entities and entity expansion are rejected before anything is read or fetched.
/// Corrupt zips (<see cref="InvalidDataException"/>) and the size cap (<see cref="IOException"/>) both fail as
/// <c>extraction_failed</c>; the generic handler in the processor covers every other parser error.
/// </summary>
internal static partial class DocxTextExtractor
{
    private const string WordNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";
    private const string McNs = "http://schemas.openxmlformats.org/markup-compatibility/2006";
    private const string DocumentPart = "word/document.xml";

    [GeneratedRegex("^(Title|Heading[1-9])$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex HeadingStyle();

    public static List<ExtractedSection> Extract(Stream content, IngestionOptions options, CancellationToken ct)
    {
        try
        {
            var seekable = ExtractionStreams.Seekable(content, options.MaxExtractedBytes, ct); // not disposed: the caller owns the stream
            using var archive = new ZipArchive(seekable, ZipArchiveMode.Read, leaveOpen: true);
            var entry = archive.GetEntry(DocumentPart) ?? throw new DocumentProcessingException(FailureReasonCodes.ExtractionFailed);
            using var xml = ZipEntryReader.OpenBounded(entry, options.MaxExtractedBytes);
            return Parse(xml, options, ct);
        }
        catch (Exception ex) when (ex is InvalidDataException or IOException or XmlException)
        {
            // InflatedSizeLimitException derives from IOException; corrupt archives raise InvalidDataException.
            throw new DocumentProcessingException(FailureReasonCodes.ExtractionFailed);
        }
    }

    private static List<ExtractedSection> Parse(Stream xml, IngestionOptions options, CancellationToken ct)
    {
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 0,
            MaxCharactersInDocument = options.MaxExtractedBytes,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
            Async = false,
        };

        var sections = new List<ExtractedSection>();
        var paragraphs = new List<string>();
        string? heading = null;
        var open = new Stack<Paragraph>();
        var fallbackDepth = 0;
        var inText = false;
        var charCount = 0L;

        void CloseSection()
        {
            if (paragraphs.Count > 0)
            {
                sections.Add(new ExtractedSection(string.Join("\n\n", paragraphs), Page: null, heading));
                paragraphs.Clear();
            }
        }

        void EndParagraph()
        {
            var finished = open.Pop();
            var text = finished.Text.ToString();
            if (string.IsNullOrWhiteSpace(text))
            {
                return;
            }

            if (finished.Style is not null && HeadingStyle().IsMatch(finished.Style))
            {
                CloseSection();
                heading = text.Trim();
            }

            paragraphs.Add(text);
        }

        using var reader = XmlReader.Create(xml, settings);
        while (reader.Read())
        {
            var word = reader.NamespaceURI == WordNs;
            switch (reader.NodeType)
            {
                case XmlNodeType.Element:
                    if (reader.NamespaceURI == McNs && reader.LocalName == "Fallback")
                    {
                        // The Choice branch holds the same text as the Fallback one: read it only once.
                        if (!reader.IsEmptyElement)
                        {
                            fallbackDepth++;
                        }

                        break;
                    }

                    if (fallbackDepth > 0 || !word)
                    {
                        break;
                    }

                    switch (reader.LocalName)
                    {
                        case "p" when !reader.IsEmptyElement:
                            ct.ThrowIfCancellationRequested();
                            open.Push(new Paragraph());
                            break;
                        case "pStyle" when open.Count > 0:
                            open.Peek().Style = reader.GetAttribute("val", WordNs);
                            break;
                        case "t" when open.Count > 0 && !reader.IsEmptyElement:
                            inText = true;
                            break;
                        case "tab" when open.Count > 0:
                            open.Peek().Text.Append('\t');
                            break;
                        case "br" or "cr" when open.Count > 0:
                            open.Peek().Text.Append('\n');
                            break;
                    }

                    break;
                case XmlNodeType.Text or XmlNodeType.SignificantWhitespace or XmlNodeType.Whitespace when inText && open.Count > 0:
                    charCount += reader.Value.Length;
                    if (charCount * sizeof(char) > options.MaxExtractedBytes)
                    {
                        throw new DocumentProcessingException(FailureReasonCodes.ExtractionFailed);
                    }

                    open.Peek().Text.Append(reader.Value);
                    break;
                case XmlNodeType.EndElement:
                    if (reader.NamespaceURI == McNs && reader.LocalName == "Fallback")
                    {
                        fallbackDepth = Math.Max(0, fallbackDepth - 1);
                    }
                    else if (fallbackDepth == 0 && word && reader.LocalName == "t")
                    {
                        inText = false;
                    }
                    else if (fallbackDepth == 0 && word && reader.LocalName == "p" && open.Count > 0)
                    {
                        EndParagraph();
                    }

                    break;
            }
        }

        CloseSection();
        return sections;
    }

    private sealed class Paragraph
    {
        public StringBuilder Text { get; } = new();

        public string? Style { get; set; }
    }
}
