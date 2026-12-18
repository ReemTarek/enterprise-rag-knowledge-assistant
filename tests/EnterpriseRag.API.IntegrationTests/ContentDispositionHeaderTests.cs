using EnterpriseRag.API.Http;

namespace EnterpriseRag.API.IntegrationTests;

public class ContentDispositionHeaderTests
{
    [Fact]
    public void PlainAsciiName_GetsQuotedFallbackAndEncodedName()
    {
        Assert.Equal("attachment; filename=\"report.pdf\"; filename*=UTF-8''report.pdf", ContentDispositionHeader.Attachment("report.pdf"));
    }

    [Fact]
    public void Spaces_AndReservedCharacters_ArePercentEncodedInTheExtendedName()
    {
        var header = ContentDispositionHeader.Attachment("a b;c'd(e)*.txt");

        Assert.Contains("filename*=UTF-8''a%20b%3Bc%27d%28e%29%2A.txt", header);
        Assert.Contains("filename=\"a b_c'd(e)*.txt\"", header);
    }

    [Fact]
    public void Arabic_IsUtf8PercentEncoded_AndFallbackIsAscii()
    {
        var header = ContentDispositionHeader.Attachment("تقرير.txt");

        Assert.Contains("filename*=UTF-8''" + Uri.EscapeDataString("تقرير") + ".txt", header);
        Assert.All(header, c => Assert.True(c < 128));
        Assert.Contains("filename=\"_____.txt\"", header);
    }

    [Theory]
    [InlineData("evil\r\nSet-Cookie: x=1.txt")]
    [InlineData("evil\nX-Injected: 1.txt")]
    [InlineData("quote\"inside.txt")]
    [InlineData("back\\slash.txt")]
    [InlineData("nul\0byte.txt")]
    [InlineData("tab\tchar.txt")]
    public void ControlAndQuotingCharacters_CannotBreakOutOfTheHeader(string name)
    {
        var header = ContentDispositionHeader.Attachment(name);

        Assert.DoesNotContain('\r', header);
        Assert.DoesNotContain('\n', header);
        Assert.DoesNotContain('\0', header);
        Assert.DoesNotContain('\t', header);
        Assert.StartsWith("attachment; filename=\"", header);
        // Exactly the two quotes around the fallback; nothing from the name can add a third.
        Assert.Equal(2, header.Count(c => c == '"'));
        Assert.DoesNotContain('\\', header);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void EmptyName_FallsBackToDocument(string? name) =>
        Assert.Equal("attachment; filename=\"document\"; filename*=UTF-8''document", ContentDispositionHeader.Attachment(name));

    [Fact]
    public void BidiOverride_IsEncodedNotRaw()
    {
        var header = ContentDispositionHeader.Attachment("a\u202Eb.txt");

        Assert.Contains("%E2%80%AE", header);
        Assert.All(header, c => Assert.True(c < 128));
    }
}
