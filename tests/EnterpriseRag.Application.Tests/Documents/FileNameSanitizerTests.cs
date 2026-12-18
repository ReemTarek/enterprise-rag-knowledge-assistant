using EnterpriseRag.Application.Documents;

namespace EnterpriseRag.Application.Tests.Documents;

public class FileNameSanitizerTests
{
    [Theory]
    [InlineData("../../etc/passwd", "passwd", "")]
    [InlineData("..\\..\\win.ini", "win.ini", "ini")]
    [InlineData("C:\\Users\\me\\Documents\\report.pdf", "report.pdf", "pdf")]
    [InlineData("/var/tmp/report.pdf", "report.pdf", "pdf")]
    [InlineData("\\\\server\\share\\report.pdf", "report.pdf", "pdf")]
    [InlineData("dir/sub\\mixed/name.txt", "name.txt", "txt")]
    public void FileNameSanitizer_PathTraversalAndAbsolutePaths_KeepOnlyLastSegment(string input, string expected, string extension)
    {
        var result = FileNameSanitizer.Sanitize(input);
        Assert.Equal(expected, result.Name);
        Assert.Equal(extension, result.Extension);
        Assert.DoesNotContain('/', result.Name);
        Assert.DoesNotContain('\\', result.Name);
    }

    [Theory]
    [InlineData("re\0port.pdf", "report.pdf")]
    [InlineData("a\u0001b\u001Fc\u007F\u0085\u009F.pdf", "abc.pdf")]
    [InlineData("line\r\nbreak.pdf", "linebreak.pdf")]
    [InlineData("tab\there.pdf", "tabhere.pdf")]
    public void FileNameSanitizer_StripsNullBytesAndControlCharacters(string input, string expected) =>
        Assert.Equal(expected, FileNameSanitizer.Sanitize(input).Name);

    [Fact]
    public void FileNameSanitizer_RtlOverrideAttack_IsNeutralised()
    {
        var result = FileNameSanitizer.Sanitize("invoice\u202Egnp.exe");
        Assert.Equal("invoicegnp.exe", result.Name);
        Assert.Equal("exe", result.Extension);
    }

    [Theory]
    [InlineData("a\u200Bb\u200C\u200D\u200E\u200Fc.pdf")]
    [InlineData("a\u202Ab\u202B\u202C\u202D\u202Ec.pdf")]
    [InlineData("a\u2066b\u2067\u2068\u2069c.pdf")]
    [InlineData("\uFEFFab\uFEFFc.pdf")]
    public void FileNameSanitizer_StripsBidiAndFormatCharacters(string input) =>
        Assert.Equal("abc.pdf", FileNameSanitizer.Sanitize(input).Name);

    [Fact]
    public void FileNameSanitizer_UnpairedSurrogates_AreRemoved() =>
        Assert.Equal("ab.pdf", FileNameSanitizer.Sanitize("a\uD800b\uDC00.pdf").Name);

    [Theory]
    [InlineData("  report.pdf  ", "report.pdf")]
    [InlineData("report.pdf. . .", "report.pdf")]
    [InlineData("my    quarterly \u00A0 report.pdf", "my quarterly report.pdf")]
    public void FileNameSanitizer_TrimsAndCollapsesWhitespace_AndTrailingDots(string input, string expected) =>
        Assert.Equal(expected, FileNameSanitizer.Sanitize(input).Name);

    [Fact]
    public void FileNameSanitizer_VeryLongName_IsCappedAt255_KeepingExtension()
    {
        var result = FileNameSanitizer.Sanitize(new string('a', 400) + ".docx");
        Assert.Equal(255, result.Name.Length);
        Assert.EndsWith("a.docx", result.Name, StringComparison.Ordinal);
        Assert.Equal("docx", result.Extension);
    }

    [Fact]
    public void FileNameSanitizer_VeryLongName_DoesNotSplitSurrogatePairs()
    {
        var result = FileNameSanitizer.Sanitize(string.Concat(Enumerable.Repeat("\U0001F600", 200)) + ".pdf");
        Assert.True(result.Name.Length <= 255);
        Assert.EndsWith(".pdf", result.Name, StringComparison.Ordinal);
        Assert.False(char.IsHighSurrogate(result.Name[^5]));
    }

    [Theory]
    [InlineData("Jahresbericht Über Größe.pdf")]
    [InlineData("تقرير سنوي.pdf")]
    [InlineData("📄 notes 🚀.txt")]
    [InlineData("日本語のファイル.docx")]
    public void FileNameSanitizer_PreservesUnicodeNames(string input) =>
        Assert.Equal(input, FileNameSanitizer.Sanitize(input).Name);

    [Theory]
    [InlineData("invoice.pdf.exe", "exe")]
    [InlineData("archive.exe.pdf", "pdf")]
    [InlineData("Report.PDF", "pdf")]
    [InlineData("noextension", "")]
    [InlineData("trailingdot.", "")]
    public void FileNameSanitizer_DoubleExtensions_PreservedAsText_ExtensionIsLast(string input, string extension)
    {
        var result = FileNameSanitizer.Sanitize(input);
        Assert.Equal(extension, result.Extension);
        Assert.StartsWith(input.TrimEnd('.'), result.Name, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    [InlineData("....")]
    [InlineData(". . .")]
    [InlineData("../..")]
    [InlineData("\u202E\u200B")]
    public void FileNameSanitizer_EmptyOrDotsOnly_FallsBackToDocument(string? input)
    {
        Assert.Equal(new SanitizedFileName("document", ""), FileNameSanitizer.Sanitize(input));
        Assert.Equal(new SanitizedFileName("document.pdf", "pdf"), FileNameSanitizer.Sanitize(input, "pdf"));
    }
}
