using System.IO.Compression;
using System.Security;
using System.Text;

namespace EnterpriseRag.Infrastructure.Tests.Extraction.Builders;

/// <summary>Builds small DOCX packages (a zip with <c>word/document.xml</c>) from body XML or a raw document part.</summary>
public static class DocxBuilder
{
    public const string WordNs = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    public static string Paragraph(string text, string? style = null) =>
        $"<w:p>{(style is null ? "" : $"<w:pPr><w:pStyle w:val=\"{style}\"/></w:pPr>")}<w:r><w:t xml:space=\"preserve\">{SecurityElement.Escape(text)}</w:t></w:r></w:p>";

    public static string Runs(params string[] texts) =>
        "<w:p>" + string.Concat(texts.Select(t => $"<w:r><w:t xml:space=\"preserve\">{SecurityElement.Escape(t)}</w:t></w:r>")) + "</w:p>";

    public static string Table(params string[][] rows) =>
        "<w:tbl>" + string.Concat(rows.Select(r => "<w:tr>" + string.Concat(r.Select(c => $"<w:tc>{Paragraph(c)}</w:tc>")) + "</w:tr>")) + "</w:tbl>";

    public static string Document(string bodyXml) =>
        $"<?xml version=\"1.0\" encoding=\"UTF-8\" standalone=\"yes\"?><w:document xmlns:w=\"{WordNs}\"><w:body>{bodyXml}</w:body></w:document>";

    public static byte[] FromBody(string bodyXml) => FromDocumentPart(Document(bodyXml));

    public static byte[] FromDocumentPart(string documentXml, Action<ZipArchive>? extra = null)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            AddText(zip, "[Content_Types].xml", "<?xml version=\"1.0\"?><Types xmlns=\"http://schemas.openxmlformats.org/package/2006/content-types\"><Default Extension=\"xml\" ContentType=\"application/xml\"/></Types>");
            AddText(zip, "word/document.xml", documentXml);
            extra?.Invoke(zip);
        }

        return ms.ToArray();
    }

    public static void AddText(ZipArchive zip, string name, string content)
    {
        var entry = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var stream = entry.Open();
        stream.Write(new UTF8Encoding(false).GetBytes(content));
    }

    /// <summary>Sets the uncompressed size declared in every local header and central directory record (a lying archive).</summary>
    public static byte[] WithDeclaredUncompressedSize(byte[] zip, uint declared)
    {
        var copy = (byte[])zip.Clone();
        for (var i = 0; i + 30 < copy.Length; i++)
        {
            if (copy[i] == 0x50 && copy[i + 1] == 0x4B && copy[i + 2] == 0x03 && copy[i + 3] == 0x04)
            {
                BitConverter.TryWriteBytes(copy.AsSpan(i + 22, 4), declared);
            }
            else if (copy[i] == 0x50 && copy[i + 1] == 0x4B && copy[i + 2] == 0x01 && copy[i + 3] == 0x02)
            {
                BitConverter.TryWriteBytes(copy.AsSpan(i + 24, 4), declared);
            }
        }

        return copy;
    }
}
