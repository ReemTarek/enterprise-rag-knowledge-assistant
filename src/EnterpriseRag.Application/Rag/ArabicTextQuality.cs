using EnterpriseRag.Domain.Documents;

namespace EnterpriseRag.Application.Rag;

/// <summary>
/// A cheap check (no OCR, no model) for the known weak spot of PDF text extraction: some producers draw the dots of Arabic
/// letters as separate glyphs without a Unicode mapping, so dotted letters (ب ت ث ج خ ذ ز ش ض ظ غ ف ق ن ي ة) disappear or
/// come back as dotless forms (ٮ ٯ ڡ ں). Such text still indexes, but search over it is weak. When an Arabic PDF shows that
/// signature the version gets the warning code <see cref="LowQualityWarning"/> so users can be told to upload the DOCX or a
/// better PDF. Only PDFs are judged (DOCX and TXT keep logical text). Heuristic: enough Arabic letters to judge, and either
/// a visible share of dotless forms or a dotted-letter share far below what ordinary Arabic has (about a third of letters).
/// </summary>
public static class ArabicTextQuality
{
    public const string LowQualityWarning = "arabic_pdf_low_quality";

    /// <summary>Fewer Arabic letters than this is too little evidence (a title, a few quoted words).</summary>
    internal const int MinArabicLetters = 120;

    /// <summary>Arabic must be a real part of the document, not a few words in a Latin text.</summary>
    internal const double MinArabicShareOfLetters = 0.2;

    internal const double MaxHealthyDotlessFormShare = 0.02;
    internal const double MinHealthyDottedShare = 0.12;

    public static string? Assess(DetectedFileType type, IEnumerable<string> sectionTexts)
    {
        ArgumentNullException.ThrowIfNull(sectionTexts);
        if (type != DetectedFileType.Pdf)
        {
            return null;
        }

        long letters = 0, arabic = 0, dotted = 0, dotlessForms = 0;
        foreach (var text in sectionTexts)
        {
            foreach (var c in text)
            {
                if (!char.IsLetter(c))
                {
                    continue;
                }

                letters++;
                if (!IsArabicLetter(c))
                {
                    continue;
                }

                arabic++;
                if (IsDotted(c))
                {
                    dotted++;
                }
                else if (IsDotlessForm(c))
                {
                    dotlessForms++;
                }
            }
        }

        if (arabic < MinArabicLetters || arabic < letters * MinArabicShareOfLetters)
        {
            return null;
        }

        var degraded = dotlessForms > arabic * MaxHealthyDotlessFormShare || dotted < arabic * MinHealthyDottedShare;
        return degraded ? LowQualityWarning : null;
    }

    private static bool IsArabicLetter(char c) => c is >= '\u0621' and <= '\u064A' or >= '\u066E' and <= '\u06D3' or >= '\u0750' and <= '\u077F';

    // Base letters that carry dots (Arabic and the common Persian/Urdu additions).
    private static bool IsDotted(char c) =>
        c is '\u0628' or '\u062A' or '\u062B' or '\u062C' or '\u062E' or '\u0630' or '\u0632' or '\u0634' or '\u0636' or '\u0638'
            or '\u063A' or '\u0641' or '\u0642' or '\u0646' or '\u064A' or '\u0629' or '\u0626' or '\u067E' or '\u0686' or '\u0698';

    private static bool IsDotlessForm(char c) => c is '\u066E' or '\u066F' or '\u06A1' or '\u06BA';
}
