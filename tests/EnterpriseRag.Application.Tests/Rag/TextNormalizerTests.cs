using EnterpriseRag.Application.Rag;

namespace EnterpriseRag.Application.Tests.Rag;

public sealed class TextNormalizerTests
{
    [Theory]
    [InlineData("e\u0301", "é")]
    [InlineData("A\u0308", "Ä")]
    public void Normalize_ComposesToNfc(string input, string expected) =>
        Assert.Equal(expected, TextNormalizer.Normalize(input));

    [Theory]
    [InlineData("العَرَبِيَّة", "العربية")]
    [InlineData("كتـــاب", "كتاب")]
    public void Normalize_RemovesTatweelAndHarakat_KeepsLetters(string input, string expected) =>
        Assert.Equal(expected, TextNormalizer.Normalize(input));

    [Fact]
    public void Normalize_FoldsArabicPresentationForms() =>
        Assert.Equal("ال", TextNormalizer.Normalize("\uFE8D\uFEDF"));

    [Fact]
    public void Normalize_FoldsPresentationFormLigature_ToLogicalLetters() =>
        Assert.Equal("لا", TextNormalizer.Normalize("\uFEFB"));

    [Fact]
    public void Normalize_PreservesGermanEszettAndUmlauts()
    {
        const string text = "Straße Übergrößenträger";
        Assert.Equal(text, TextNormalizer.Normalize(text));
    }

    [Fact]
    public void Normalize_ComposesDecomposedGermanUmlauts() =>
        Assert.Equal("Größe für Äpfel", TextNormalizer.Normalize("Gro\u0308\u00DFe fu\u0308r A\u0308pfel"));

    [Fact]
    public void Normalize_JoinsLineBreakHyphenation_OnlyBeforeLowercase()
    {
        Assert.Equal("Verwaltung", TextNormalizer.Normalize("Verwal-\ntung"));
        Assert.Equal("Nord-Süd", TextNormalizer.Normalize("Nord-\nSüd"));
    }

    [Fact]
    public void Normalize_StripsBidiControls_KeepsOrder() =>
        Assert.Equal("abc مرحبا", TextNormalizer.Normalize("abc \u200Fمرحبا"));

    [Fact]
    public void Normalize_KeepsZeroWidthNonJoiner_AndRemovesOtherFormatControls()
    {
        Assert.Equal("می\u200Cخواهم", TextNormalizer.Normalize("می\u200Cخواهم"));
        Assert.Equal("ab", TextNormalizer.Normalize("\uFEFFa\u202Ab\u202C\u2066\u2069\u200E"));
    }

    [Fact]
    public void Normalize_CollapsesWhitespace_KeepsParagraphBreaks()
    {
        Assert.Equal("one two\n\nthree four", TextNormalizer.Normalize("  one \t  two  \r\n\r\n\n  three\nfour \n"));
        Assert.Equal("a b", TextNormalizer.Normalize("a\u00A0\u00A0b"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("\0\0\0")]
    [InlineData("  \n \t ")]
    public void Normalize_EmptyAndNullBytes_ReturnEmpty(string? input) =>
        Assert.Equal(string.Empty, TextNormalizer.Normalize(input!));

    [Fact]
    public void Normalize_RemovesNullAndControlCharacters_FromText() =>
        Assert.Equal("ab c", TextNormalizer.Normalize("a\0b\u0007 c"));

    [Fact]
    public void Normalize_LoneSurrogate_DoesNotThrow() =>
        Assert.Equal("ab", TextNormalizer.Normalize("a\uD800b"));

    [Fact]
    public void Normalize_IsIdempotent()
    {
        const string text = "Verwal-\ntung  العَرَبِيَّة\n\nStraße \uFEDF";
        var once = TextNormalizer.Normalize(text);
        Assert.Equal(once, TextNormalizer.Normalize(once));
    }
}
