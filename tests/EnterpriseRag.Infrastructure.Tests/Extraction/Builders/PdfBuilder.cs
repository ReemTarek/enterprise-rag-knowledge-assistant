using System.Globalization;
using System.Text;

namespace EnterpriseRag.Infrastructure.Tests.Extraction.Builders;

/// <summary>
/// Writes a minimal, valid, deterministic PDF (Helvetica, WinAnsi) so tests need no binary fixtures for Latin text.
/// A page given as <c>null</c> has no text layer (only a filled rectangle, like a scanned page without OCR). Characters
/// outside Latin-1 are rejected: Arabic is covered by the real fixture <c>arabic-sample.pdf</c>.
/// </summary>
public static class PdfBuilder
{
    public static byte[] Build(params string?[] pages) => Build(encrypted: false, pages);

    /// <summary>
    /// With <paramref name="encrypted"/> the file carries a Standard security handler (RC4 40 bit) whose owner/user
    /// entries do not match the empty password, so a reader must ask for a password (a "password to open" PDF).
    /// </summary>
    public static byte[] Build(bool encrypted, params string?[] pages)
    {
        var latin1 = Encoding.Latin1;
        var bodies = new List<string>();
        var pageCount = pages.Length;
        var firstPageObj = 4;

        bodies.Add("<< /Type /Catalog /Pages 2 0 R >>");
        bodies.Add($"<< /Type /Pages /Kids [{string.Join(' ', Enumerable.Range(0, pageCount).Select(i => $"{firstPageObj + (2 * i)} 0 R"))}] /Count {pageCount} >>");
        bodies.Add("<< /Type /Font /Subtype /Type1 /BaseFont /Helvetica /Encoding /WinAnsiEncoding >>");
        for (var i = 0; i < pageCount; i++)
        {
            var contentObj = firstPageObj + (2 * i) + 1;
            bodies.Add($"<< /Type /Page /Parent 2 0 R /MediaBox [0 0 595 842] /Resources << /Font << /F1 3 0 R >> >> /Contents {contentObj} 0 R >>");
            var content = pages[i] is null ? "0.8 g 50 700 200 40 re f" : TextContent(pages[i]!);
            bodies.Add($"<< /Length {latin1.GetByteCount(content)} >>\nstream\n{content}\nendstream");
        }

        if (encrypted)
        {
            var hex = new string('A', 64);
            bodies.Add($"<< /Filter /Standard /V 1 /R 2 /Length 40 /P -4 /O <{hex}> /U <{hex}> >>");
        }

        var output = new MemoryStream();
        void Write(string s) => output.Write(latin1.GetBytes(s));

        Write("%PDF-1.4\n");
        var offsets = new List<long>();
        for (var i = 0; i < bodies.Count; i++)
        {
            offsets.Add(output.Position);
            Write($"{i + 1} 0 obj\n{bodies[i]}\nendobj\n");
        }

        var xref = output.Position;
        Write($"xref\n0 {bodies.Count + 1}\n0000000000 65535 f \n");
        foreach (var offset in offsets)
        {
            Write(offset.ToString("D10", CultureInfo.InvariantCulture) + " 00000 n \n");
        }

        var encrypt = encrypted ? $" /Encrypt {bodies.Count} 0 R /ID [<00112233445566778899AABBCCDDEEFF> <00112233445566778899AABBCCDDEEFF>]" : "";
        Write($"trailer\n<< /Size {bodies.Count + 1} /Root 1 0 R{encrypt} >>\nstartxref\n{xref}\n%%EOF\n");
        return output.ToArray();
    }

    private static string TextContent(string text)
    {
        var sb = new StringBuilder("BT /F1 12 Tf 14 TL 50 780 Td\n");
        foreach (var line in text.Split('\n'))
        {
            foreach (var c in line)
            {
                if (c > 0xFF)
                {
                    throw new ArgumentException("PdfBuilder supports Latin-1 text only.", nameof(text));
                }
            }

            sb.Append('(').Append(line.Replace("\\", "\\\\").Replace("(", "\\(").Replace(")", "\\)")).Append(") Tj T*\n");
        }

        return sb.Append("ET").ToString();
    }
}
