namespace EnterpriseRag.Application.Answers;

/// <summary>
/// Cheap language guess for the three supported languages (the answer is requested in the language of the question).
/// <c>ar</c> when Arabic-script letters are the majority of the letters, <c>de</c> when the text has an umlaut or <c>ß</c> or at least
/// two German function words, otherwise <c>en</c> (which is also the fallback for French and mixed questions: the model still
/// answers from the context, only the reply language hint is imprecise).
/// </summary>
public static class QuestionLanguage
{
    // Function words that are not ordinary English words ("was", "an", "in", "so" are deliberately absent).
    private static readonly HashSet<string> GermanStopWords = new(StringComparer.Ordinal)
    {
        "der", "die", "das", "und", "ist", "nicht", "ich", "wie", "viele", "habe", "haben", "ein", "eine", "mit", "für", "von",
        "zu", "wann", "wer", "welche", "welcher", "kann", "muss", "ob", "den", "dem", "des", "sind", "wird", "auch", "auf", "bei", "nach",
    };

    public static string Detect(string question)
    {
        if (string.IsNullOrWhiteSpace(question))
        {
            return "en";
        }

        var letters = 0;
        var arabic = 0;
        var umlaut = false;
        foreach (var ch in question)
        {
            if (!char.IsLetter(ch))
            {
                continue;
            }

            letters++;
            if (IsArabicScript(ch))
            {
                arabic++;
            }
            else if (ch is 'ä' or 'ö' or 'ü' or 'ß' or 'Ä' or 'Ö' or 'Ü' or 'ẞ')
            {
                umlaut = true;
            }
        }

        if (letters > 0 && arabic * 2 > letters)
        {
            return "ar";
        }

        if (umlaut)
        {
            return "de";
        }

        return CountGermanStopWords(question) >= 2 ? "de" : "en";
    }

    private static bool IsArabicScript(char ch) =>
        ch is >= '\u0600' and <= '\u06FF' or >= '\u0750' and <= '\u077F' or >= '\u08A0' and <= '\u08FF'
            or >= '\uFB50' and <= '\uFDFF' or >= '\uFE70' and <= '\uFEFF';

    private static int CountGermanStopWords(string text)
    {
        var count = 0;
        foreach (var word in text.ToLowerInvariant().Split(
                     [' ', '\t', '\r', '\n', '.', ',', ';', ':', '!', '?', '"', '\'', '(', ')', '-', '/'], StringSplitOptions.RemoveEmptyEntries))
        {
            if (GermanStopWords.Contains(word))
            {
                count++;
            }
        }

        return count;
    }
}
