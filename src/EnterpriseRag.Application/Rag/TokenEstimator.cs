namespace EnterpriseRag.Application.Rag;

/// <summary>
/// Cheap token estimate: every whitespace-separated word counts <c>max(1, ceil(length / 4.0))</c>. It is an
/// approximation (real tokenizers differ by language); the embedding model's context is far larger than a chunk
/// (bge-m3: 8192), so the error is tolerable. The estimate is additive over words, so a chunk's count is the sum of its
/// parts.
/// </summary>
public static class TokenEstimator
{
    public static int Estimate(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return 0;
        }

        var total = 0;
        var length = 0;
        foreach (var c in text)
        {
            if (char.IsWhiteSpace(c))
            {
                total += WordTokens(length);
                length = 0;
            }
            else
            {
                length++;
            }
        }

        return total + WordTokens(length);
    }

    internal static int WordTokens(int wordLength) => wordLength == 0 ? 0 : Math.Max(1, (wordLength + 3) / 4);
}
