using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Infrastructure.Ai;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Infrastructure.Tests.Ai;

/// <summary>Runs against the real local Ollama; skipped with a visible reason when it or a model is absent (CI has none).</summary>
public sealed class OllamaLiveTests
{
    private static OllamaOptions Options() => new()
    {
        BaseUrl = OllamaFactAttribute.BaseUrl,
        EmbeddingModel = "bge-m3",
        EmbeddingDimensions = 1024,
        ChatModel = "qwen3:8b",
        TimeoutSeconds = 180,
    };

    private static OllamaHttpClient Http(OllamaOptions options) =>
        new(new HttpClient(new SocketsHttpHandler()) { BaseAddress = new Uri(options.BaseUrl), Timeout = Timeout.InfiniteTimeSpan },
            options,
            new CapturingLogger<OllamaHttpClient>());

    // Eight sentences' worth of check, reconstructed (the original 2026-12-20 set was not stored): one fact in English,
    // Arabic and German, one unrelated topic in the same three languages, and one question per language.
    private static readonly string[] Leave =
    [
        "Employees are entitled to 30 days of paid annual leave.",
        "يحق للموظفين الحصول على 30 يوماً من الإجازة السنوية المدفوعة.",
        "Mitarbeitende haben Anspruch auf 30 Tage bezahlten Jahresurlaub.",
    ];

    private static readonly string[] Cooking =
    [
        "Whisk two eggs with a cup of flour and bake the cake for 40 minutes.",
        "اخفق بيضتين مع كوب من الدقيق واخبز الكعكة لمدة 40 دقيقة.",
        "Zwei Eier mit einer Tasse Mehl verrühren und den Kuchen 40 Minuten backen.",
    ];

    private static readonly string[] Questions =
    [
        "How many vacation days do employees get?",
        "كم عدد أيام الإجازة التي يحصل عليها الموظفون؟",
        "Wie viele Urlaubstage haben Mitarbeitende?",
    ];

    private static double Cosine(float[] a, float[] b)
    {
        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }

        return dot / (Math.Sqrt(na) * Math.Sqrt(nb));
    }

    [OllamaFact("bge-m3")]
    public async Task Bge_M3_Returns1024Dimensions()
    {
        var options = Options();
        var service = new OllamaEmbeddingService(Http(options), options);

        var vectors = await service.EmbedAsync(["hello", "مرحبا", "Guten Tag"], EmbeddingPurpose.Document, CancellationToken.None);

        Assert.Equal(3, vectors.Count);
        Assert.All(vectors, v => Assert.Equal(1024, v.Length));
        Assert.All(vectors, v => Assert.Contains(v, x => x != 0f));
    }

    [OllamaFact("bge-m3")]
    public async Task Bge_M3_RanksTranslationAboveUnrelated_ForArabicEnglishGerman()
    {
        var options = Options();
        var service = new OllamaEmbeddingService(Http(options), options);
        var passages = await service.EmbedAsync([.. Leave, .. Cooking], EmbeddingPurpose.Document, CancellationToken.None);
        var queries = await service.EmbedAsync(Questions, EmbeddingPurpose.Query, CancellationToken.None);

        for (var q = 0; q < queries.Count; q++)
        {
            var related = passages.Take(3).Select(p => Cosine(queries[q], p)).ToList();
            var unrelated = passages.Skip(3).Select(p => Cosine(queries[q], p)).ToList();
            // every translation of the answer (same and other languages) must beat every unrelated sentence
            Assert.True(related.Min() > unrelated.Max(), $"question {q}: related min {related.Min():F3} <= unrelated max {unrelated.Max():F3}");
        }
    }

    [OllamaFact("qwen3:8b")]
    public async Task Qwen3_Reply_HasNoThinkBlock()
    {
        var options = Options();
        var service = new OllamaChatCompletionService(Http(options), options);

        var result = await service.CompleteAsync(
            new ChatCompletionRequest([new PromptMessage(PromptRole.User, "What is 2 + 3? Answer with the number only.")], MaxOutputTokens: 400),
            CancellationToken.None);

        Assert.False(string.IsNullOrWhiteSpace(result.Text));
        Assert.DoesNotContain("<think>", result.Text, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("</think>", result.Text, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("5", result.Text);
    }
}
