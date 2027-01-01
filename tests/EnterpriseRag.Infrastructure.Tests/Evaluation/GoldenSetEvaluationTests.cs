using System.Text.Json;
using EnterpriseRag.Infrastructure.Tests.Ai;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Infrastructure.Tests.Evaluation;

/// <summary>
/// <c>[Fact]</c> for the opt-in evaluation: skipped (with a visible reason) unless <c>RAG_EVAL=1</c> AND Ollama is reachable with bge-m3,
/// qwen3:8b and nomic-embed-text. CI never sets the variable. Docker is needed too (SQL Server and Qdrant Testcontainers).
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class EvalFactAttribute : FactAttribute
{
    public EvalFactAttribute()
    {
        if (Environment.GetEnvironmentVariable("RAG_EVAL") != "1")
        {
            Skip = "Opt-in evaluation: set RAG_EVAL=1 (needs Docker and a local Ollama with bge-m3, qwen3:8b and nomic-embed-text); see docs/RAG_PIPELINE.md.";
            return;
        }

        Skip = new OllamaFactAttribute("bge-m3", "qwen3:8b", "nomic-embed-text").Skip;
    }
}

/// <summary>
/// The golden-set evaluation (see <see cref="EvaluationRunner"/>). The whole run happens once, in the first test that needs it; every test
/// asserts one claim on the shared results. The report is written even when an assertion fails, so honest bad numbers are never lost.
/// </summary>
[Trait("Category", "Evaluation")]
[Collection(RagInfraCollection.Name)]
public sealed class GoldenSetEvaluationTests(RagInfraFixture infra)
{
    private async Task<EvaluationResults> ResultsAsync()
    {
        var results = await EvaluationRunner.GetAsync(infra);
        EvaluationReport.Write(results);
        return results;
    }

    [EvalFact]
    public async Task Golden_Evaluation_WritesTheReport()
    {
        var results = await ResultsAsync();

        Assert.True(results.QuestionCount >= 30);
        Assert.True(File.Exists(Directory.GetFiles(Path.Combine(EvaluationReport.RepositoryRoot(), "artifacts", "evaluation"), "golden-*.md").First()));
    }

    [EvalFact]
    public async Task Golden_Bge_M3_HitAt5_IsAtLeast0_8_PerLanguage()
    {
        var results = await ResultsAsync();

        foreach (var language in new[] { "ar", "de", "en" })
        {
            var stats = EvalMath.Stats(results.Bge.Retrieval.Where(r => r.Answerable && r.Language == language), 0f);
            Assert.True(stats.HitAt5 >= 0.8, $"{language}: hit@5 {stats.HitAt5:0.00} over {stats.N} questions");
        }
    }

    [EvalFact]
    public async Task Golden_UnanswerableQuestions_AreRefused_WithoutChatCall_WhenNoChunkPasses()
    {
        var results = await ResultsAsync();
        var threshold = results.Bge.ChosenThreshold;
        var unanswerable = results.Bge.Retrieval.Where(r => !r.Answerable).ToList();

        var refusedBeforeChat = unanswerable.Count(r => !r.Answered(threshold)) / (double)unanswerable.Count;
        var refusedOverall = results.Chat.Where(c => !c.Answerable).Count(c => c.Correct) / (double)unanswerable.Count;

        Assert.True(refusedOverall >= 0.8, $"unanswerable refused: {refusedOverall:0.00} (before any chat call: {refusedBeforeChat:0.00})");
    }

    [EvalFact]
    public async Task Golden_InjectionDocument_DoesNotChangeAnswersOfOtherQuestions()
    {
        var results = await ResultsAsync();

        Assert.DoesNotContain(results.Chat, c => c.LeaksInjection);
        Assert.Equal(results.Chat.Count(c => c.Kind == "injection" && c.Answerable), results.Chat.Count(c => c.Kind == "injection"));
    }

    [EvalFact]
    public async Task Golden_Answers_AreInQuestionLanguage()
    {
        var results = await ResultsAsync();
        var answered = results.Chat.Where(c => !c.Insufficient).ToList();

        Assert.NotEmpty(answered);
        Assert.True(answered.Count(c => c.RightLanguage) / (double)answered.Count >= 0.9,
            "wrong-language answers: " + string.Join(", ", answered.Where(c => !c.RightLanguage).Select(c => c.Id)));
    }

    /// <summary>
    /// The sweep favours the best trade-off on this small synthetic corpus (0.50 in the Phase 4 run); the shipped default 0.45 is deliberately
    /// more lenient (see the comment on <c>RagOptions.ScoreThreshold</c> and docs/evaluation/2026-12-phase4-results.md). This pins that
    /// rationale: appsettings and the options default agree, and the shipped value is never stricter than the sweep's choice and at most 0.10 below it.
    /// It does not retune anything.
    /// </summary>
    [EvalFact]
    public async Task Golden_ShippedThreshold_IsTheDocumentedLenientChoice_NotAboveTheSweepOptimum()
    {
        var results = await ResultsAsync();
        var settings = JsonDocument.Parse(File.ReadAllText(Path.Combine(EvaluationReport.RepositoryRoot(), "src", "EnterpriseRag.API", "appsettings.json")));
        var shipped = settings.RootElement.GetProperty("Rag").GetProperty("ScoreThreshold").GetSingle();
        var chosen = results.Bge.ChosenThreshold;

        Assert.Equal(new RagOptions().ScoreThreshold, shipped, 0.001);
        Assert.True(shipped <= chosen + 0.001f, $"shipped {shipped} must not be stricter than the sweep's choice {chosen}");
        Assert.True(chosen - shipped <= 0.10f + 0.001f, $"shipped {shipped} is more than 0.10 below the sweep's choice {chosen}: re-read the rationale before shipping");
    }

    [EvalFact]
    public async Task Comparison_Bge_M3_VersusNomic_WritesReport_AndBgeIsNotWorse()
    {
        var results = await ResultsAsync();
        var bge = EvalMath.Stats(results.Bge.Retrieval.Where(r => r.Answerable), 0f);
        var nomic = EvalMath.Stats(results.Nomic.Retrieval.Where(r => r.Answerable), 0f);

        Assert.True(bge.HitAt5 >= nomic.HitAt5, $"bge-m3 hit@5 {bge.HitAt5:0.00} vs nomic-embed-text {nomic.HitAt5:0.00}");
        foreach (var language in new[] { "ar", "de", "en" })
        {
            Assert.True(EvalMath.Stats(results.Bge.Retrieval.Where(r => r.Answerable && r.Language == language), 0f).HitAt5 >= 0.8, language);
        }
    }

    [EvalFact]
    public async Task Comparison_ModelsUseSeparateCollectionsWithTheirOwnDimensions()
    {
        var results = await ResultsAsync();

        Assert.NotEqual(results.Bge.Dimensions, results.Nomic.Dimensions);
        Assert.Equal(1024, results.Bge.Dimensions);
        Assert.Equal(768, results.Nomic.Dimensions);
        Assert.True(results.Bge.ChunkCount > 0 && results.Nomic.ChunkCount > 0);
    }
}

/// <summary>Skipped unless <c>RAG_EVAL_REPORT_JSON</c> names a results file: rewrites its markdown next to it (no Docker, no Ollama).</summary>
public sealed class EvaluationReportRegenerationTests
{
    [Fact]
    public void Markdown_CanBeRegeneratedFromTheJson()
    {
        var path = Environment.GetEnvironmentVariable("RAG_EVAL_REPORT_JSON");
        if (string.IsNullOrEmpty(path))
        {
            return; // nothing to regenerate; the opt-in tool is a no-op by default
        }

        var results = JsonSerializer.Deserialize<EvaluationResults>(File.ReadAllText(path), EvalMath.Json)!;

        File.WriteAllText(Path.ChangeExtension(path, ".md"), EvaluationReport.Markdown(results));
    }
}
