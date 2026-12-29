using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Infrastructure.Tests.Extraction.Builders;

namespace EnterpriseRag.Infrastructure.Tests.Evaluation;

public sealed record GoldenDocument(string KnowledgeBase, string Language, string Name, string Format)
{
    public string Folder => KnowledgeBase == "B" ? "kb-b" : Language;

    public string FileName => $"{Name}.{Format}";

    public DetectedFileType Type => Format switch
    {
        "pdf" => DetectedFileType.Pdf,
        "docx" => DetectedFileType.Docx,
        _ => DetectedFileType.Txt,
    };
}

public sealed record GoldenQuestion(
    string Id, string Language, string KnowledgeBase, string Kind, string Question, string? ExpectedDocument,
    string[] Evidence, string[] AnswerContains, int? ExpectedPage, bool Answerable);

/// <summary>
/// The synthetic golden set: ten fictional-company documents (knowledge base A) in Arabic, German and English as TXT, DOCX and PDF,
/// two documents of a second knowledge base (B), and the questions. All text is original and invented for this repository (see the README).
/// Sources live in <c>Golden/source</c>; the committed files in <c>Golden/corpus</c> are produced from them by <see cref="GenerateOfficeFiles"/>
/// (DOCX, TXT) and <c>Golden/tools/make-pdfs.mjs</c> (PDF, headless Edge). Everything here reads from the build output directory.
/// </summary>
public static class GoldenCorpus
{
    public static string Root => Path.Combine(AppContext.BaseDirectory, "Evaluation", "Golden");

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public static IReadOnlyList<GoldenDocument> Documents() =>
        JsonSerializer.Deserialize<List<GoldenDocument>>(File.ReadAllText(Path.Combine(Root, "manifest.json")), Json)!;

    public static IReadOnlyList<GoldenQuestion> Questions() =>
        JsonSerializer.Deserialize<List<GoldenQuestion>>(File.ReadAllText(Path.Combine(Root, "questions.json")), Json)!;

    public static byte[] ReadFile(GoldenDocument document) => File.ReadAllBytes(Path.Combine(Root, "corpus", document.Folder, document.FileName));

    /// <summary>Lower-cases, maps every Arabic digit to ASCII, drops thousands separators and Arabic diacritics and collapses whitespace, so evidence and answers compare fairly.</summary>
    public static string Normalize(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text.Normalize(NormalizationForm.FormKC))
        {
            var mapped = c switch
            {
                >= '\u0660' and <= '\u0669' => (char)('0' + (c - '\u0660')),
                >= '\u06F0' and <= '\u06F9' => (char)('0' + (c - '\u06F0')),
                _ => c,
            };
            if (CharUnicodeInfo.GetUnicodeCategory(mapped) == UnicodeCategory.NonSpacingMark || mapped == '\u0640')
            {
                continue; // diacritics (tashkeel) and tatweel
            }

            sb.Append(char.ToLowerInvariant(mapped));
        }

        var collapsed = Regex.Replace(sb.ToString(), @"(?<=\d)[.,](?=\d{3}\b)", string.Empty); // 1.500 / 1,500 -> 1500
        collapsed = collapsed.Replace('أ', 'ا').Replace('إ', 'ا').Replace('آ', 'ا').Replace('ى', 'ي').Replace('ة', 'ه');
        return Regex.Replace(collapsed, @"\s+", " ").Trim();
    }

    public static bool ContainsAny(string text, string alternatives)
    {
        var haystack = Normalize(text);
        return alternatives.Split('|').Any(a => haystack.Contains(Normalize(a), StringComparison.Ordinal));
    }

    /// <summary>Every item must match (each item is a set of alternatives separated by <c>|</c>).</summary>
    public static bool ContainsAll(string text, IEnumerable<string> items) => items.All(item => ContainsAny(text, item));

    /// <summary>Writes DOCX and TXT corpus files from the sources. PDFs come from <c>tools/make-pdfs.mjs</c>.</summary>
    public static void GenerateOfficeFiles(string goldenDirectory)
    {
        var manifest = JsonSerializer.Deserialize<List<GoldenDocument>>(File.ReadAllText(Path.Combine(goldenDirectory, "manifest.json")), Json)!;
        foreach (var document in manifest.Where(d => d.Format is "docx" or "txt"))
        {
            var source = File.ReadAllText(Path.Combine(goldenDirectory, "source", document.Folder, document.Name + ".txt"), Encoding.UTF8).Replace("\r\n", "\n");
            var output = Path.Combine(goldenDirectory, "corpus", document.Folder, document.FileName);
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            if (document.Format == "txt")
            {
                File.WriteAllText(output, source.Replace("\n---page---\n", "\n"), new UTF8Encoding(false));
                continue;
            }

            var body = new StringBuilder();
            foreach (var block in source.Split("\n\n", StringSplitOptions.RemoveEmptyEntries).Select(b => b.Trim()))
            {
                body.Append(block.StartsWith("# ", StringComparison.Ordinal)
                    ? DocxBuilder.Paragraph(block[2..], "Heading1")
                    : DocxBuilder.Paragraph(block));
            }

            File.WriteAllBytes(output, DocxBuilder.FromBody(body.ToString()));
        }
    }
}
