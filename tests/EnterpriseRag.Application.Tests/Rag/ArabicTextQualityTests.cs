using EnterpriseRag.Application.Rag;
using EnterpriseRag.Domain.Documents;

namespace EnterpriseRag.Application.Tests.Rag;

public sealed class ArabicTextQualityTests
{
    // Ordinary modern standard Arabic, about 330 letters, with all its dots.
    private const string Healthy =
        "تحدد سياسة الإجازات السنوية حقوق الموظفين وواجباتهم في المؤسسة. يحق لكل موظف الحصول على ثلاثين يوما من الإجازة " +
        "المدفوعة في السنة، ويجب تقديم الطلب إلى المدير المباشر قبل أسبوعين على الأقل من تاريخ بدء الإجازة. " +
        "تنظر الإدارة في الطلبات حسب حاجة العمل وتبلغ الموظف بالقرار كتابة خلال خمسة أيام. " +
        "ولا يجوز ترحيل أكثر من عشرة أيام غير مستخدمة إلى السنة التالية إلا بموافقة خاصة من المدير العام.";

    private static readonly char[] DottedLetters = "بتثجخذزشضظغفقنية".ToCharArray();

    /// <summary>What a producer that draws dots as separate, unmapped glyphs delivers: dotted letters vanish or become dotless forms.</summary>
    private static string Degraded(string text, bool dotlessForms)
    {
        var chars = text.Select(c => DottedLetters.Contains(c) ? (dotlessForms ? '\u066E' : '\0') : c);
        return new string(chars.Where(c => c != '\0').ToArray());
    }

    [Fact]
    public void Assess_HealthyArabicPdfText_HasNoWarning() =>
        Assert.Null(ArabicTextQuality.Assess(DetectedFileType.Pdf, [Healthy]));

    [Fact]
    public void Assess_PdfWhereDottedLettersBecameDotlessForms_Warns() =>
        Assert.Equal(ArabicTextQuality.LowQualityWarning, ArabicTextQuality.Assess(DetectedFileType.Pdf, [Degraded(Healthy, dotlessForms: true)]));

    [Fact]
    public void Assess_PdfWhereDottedLettersVanished_Warns() =>
        Assert.Equal(ArabicTextQuality.LowQualityWarning, ArabicTextQuality.Assess(DetectedFileType.Pdf, [Degraded(Healthy, dotlessForms: false)]));

    [Fact]
    public void Assess_CountsAcrossSections()
    {
        var degraded = Degraded(Healthy, dotlessForms: false);
        var halves = new[] { degraded[..(degraded.Length / 2)], degraded[(degraded.Length / 2)..] };
        Assert.Equal(ArabicTextQuality.LowQualityWarning, ArabicTextQuality.Assess(DetectedFileType.Pdf, halves));
    }

    [Theory]
    [InlineData(DetectedFileType.Docx)]
    [InlineData(DetectedFileType.Txt)]
    public void Assess_OnlyPdfsAreJudged_BecauseOtherFormatsKeepLogicalText(DetectedFileType type) =>
        Assert.Null(ArabicTextQuality.Assess(type, [Degraded(Healthy, dotlessForms: true)]));

    [Fact]
    public void Assess_TooLittleArabic_IsNotJudged()
    {
        Assert.Null(ArabicTextQuality.Assess(DetectedFileType.Pdf, [Degraded("مرحبا بكم في النظام", dotlessForms: true)]));
        Assert.Null(ArabicTextQuality.Assess(DetectedFileType.Pdf, ["Annual leave policy for all employees " + new string('x', 400)]));
        Assert.Null(ArabicTextQuality.Assess(DetectedFileType.Pdf, []));
    }

    [Fact]
    public void Assess_MostlyLatinDocumentWithAFewDegradedArabicWords_IsNotJudged() =>
        Assert.Null(ArabicTextQuality.Assess(DetectedFileType.Pdf, [string.Concat(Enumerable.Repeat("The annual report covers all offices. ", 200)) + Degraded("مرحبا بكم في النظام الجديد", true)]));

    [Fact]
    public void Assess_DoesNotThrow_OnLoneSurrogatesAndControlCharacters() =>
        Assert.Null(ArabicTextQuality.Assess(DetectedFileType.Pdf, ["\uD800\u0001\u0000 text"]));
}
