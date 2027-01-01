using System.Diagnostics;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Answers;
using EnterpriseRag.Application.Indexing;
using EnterpriseRag.Application.Security;
using EnterpriseRag.Infrastructure.Persistence;
using EnterpriseRag.Infrastructure.Tests.Ai;
using EnterpriseRag.Shared.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseRag.Infrastructure.Tests.Evaluation;

/// <summary>Times every query embedding.</summary>
public sealed class TimingEmbedding(IEmbeddingService inner) : IEmbeddingService
{
    public List<double> QueryMs { get; } = [];

    public string Model => inner.Model;

    public int Dimensions => inner.Dimensions;

    public async Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> inputs, EmbeddingPurpose purpose, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var result = await inner.EmbedAsync(inputs, purpose, ct);
        if (purpose == EmbeddingPurpose.Query)
        {
            QueryMs.Add(sw.Elapsed.TotalMilliseconds);
        }

        return result;
    }
}

/// <summary>Times every search.</summary>
public sealed class TimingVectors(IVectorStore inner) : IVectorStore
{
    public List<double> SearchMs { get; } = [];

    public Task EnsureCollectionAsync(string collection, int dimensions, CancellationToken ct) => inner.EnsureCollectionAsync(collection, dimensions, ct);

    public Task<VectorCollectionInfo?> GetCollectionAsync(string collection, CancellationToken ct) => inner.GetCollectionAsync(collection, ct);

    public Task UpsertAsync(string collection, IReadOnlyList<VectorPoint> points, CancellationToken ct) => inner.UpsertAsync(collection, points, ct);

    public async Task<IReadOnlyList<VectorHit>> SearchAsync(string collection, float[] vector, VectorSearchFilter filter, int limit, float scoreThreshold, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var result = await inner.SearchAsync(collection, vector, filter, limit, scoreThreshold, ct);
        SearchMs.Add(sw.Elapsed.TotalMilliseconds);
        return result;
    }

    public Task SetActiveAsync(string collection, Guid versionId, bool isActive, CancellationToken ct) => inner.SetActiveAsync(collection, versionId, isActive, ct);

    public Task<long> CountByVersionAsync(string collection, Guid versionId, CancellationToken ct) => inner.CountByVersionAsync(collection, versionId, ct);

    public Task DeleteByVersionAsync(string collection, Guid versionId, CancellationToken ct) => inner.DeleteByVersionAsync(collection, versionId, ct);

    public Task DeleteByDocumentAsync(string collection, Guid documentId, CancellationToken ct) => inner.DeleteByDocumentAsync(collection, documentId, ct);

    public Task DeleteCollectionAsync(string collection, CancellationToken ct) => inner.DeleteCollectionAsync(collection, ct);
}

/// <summary>Remembers the raw model reply and the time of the last chat call (the handler strips and may discard the reply).</summary>
public sealed class RecordingChat(IChatCompletionService inner) : IChatCompletionService
{
    public string? LastReply { get; private set; }

    public int LastBlocks { get; private set; }

    public double LastMs { get; private set; }

    public int Calls { get; private set; }

    public async Task<ChatCompletionResult> CompleteAsync(ChatCompletionRequest request, CancellationToken ct)
    {
        Calls++;
        LastBlocks = Regex.Matches(request.Messages[0].Content, "<<BEGIN ").Count;
        var sw = Stopwatch.StartNew();
        var result = await inner.CompleteAsync(request, ct);
        LastMs = sw.Elapsed.TotalMilliseconds;
        LastReply = result.Text;
        return result;
    }

    public Task<IChatStream> OpenStreamAsync(ChatCompletionRequest request, CancellationToken ct) => inner.OpenStreamAsync(request, ct);
}

/// <summary>
/// The opt-in evaluation (<c>RAG_EVAL=1</c>): indexes the golden corpus through the real pipeline (upload handler, SQL queue, real extractors,
/// real chunker, real Ollama embeddings, real Qdrant) into a throwaway SQL Server and Qdrant, then measures retrieval, the score threshold,
/// the answer step with qwen3 and the prompt budget. Everything runs one Ollama call at a time. It is computed once per test run and shared.
/// </summary>
public static class EvaluationRunner
{
    private const string ChatModel = "qwen3:8b";
    private const int ProductionChunk = 700; // the shipped Rag:ChunkSize / ChunkOverlap
    private const int ProductionOverlap = 100;
    private const int SmallChunk = 150;      // stress: about 5x more chunks, so a top-5 is a real selection out of ~60 chunks
    private const int SmallOverlap = 25;
    private static readonly object Gate = new();
    private static Task<EvaluationResults>? _run;

    public static Task<EvaluationResults> GetAsync(RagInfraFixture infra)
    {
        lock (Gate)
        {
            return _run ??= RunAsync(infra);
        }
    }

    private static Dictionary<string, string?> Settings(string model, int dimensions, string queryPrefix, string documentPrefix, int chunkSize, int overlap) => new()
    {
        ["Rag:ChunkSize"] = chunkSize.ToString(),
        ["Rag:ChunkOverlap"] = overlap.ToString(),
        ["Ai:Ollama:BaseUrl"] = OllamaFactAttribute.BaseUrl,
        ["Ai:Ollama:EmbeddingModel"] = model,
        ["Ai:Ollama:EmbeddingDimensions"] = dimensions.ToString(),
        ["Ai:Ollama:QueryPrefix"] = queryPrefix,
        ["Ai:Ollama:DocumentPrefix"] = documentPrefix,
        ["Ai:Ollama:ChatModel"] = ChatModel,
        ["Ai:Ollama:MaxConcurrentChats"] = "1", // the owner's GPU is shared: strictly one Ollama call at a time
        ["Ai:Ollama:QueueWaitSeconds"] = "600",
        ["Rag:ScoreThreshold"] = "0",
    };

    private sealed class Indexed(RagStack stack, Guid user, Guid kbA, Guid kbB, int chunkCount, double seconds)
    {
        public RagStack Stack { get; } = stack;

        public Guid User { get; } = user;

        public Guid KbA { get; } = kbA;

        public Guid KbB { get; } = kbB;

        public int ChunkCount { get; } = chunkCount;

        public double Seconds { get; } = seconds;

        public Guid Kb(GoldenQuestion q) => q.KnowledgeBase == "B" ? KbB : KbA;
    }

    private static async Task<Indexed> IndexCorpusAsync(RagInfraFixture infra, string model, int dimensions, string queryPrefix, string documentPrefix, int chunkSize = ProductionChunk, int overlap = ProductionOverlap)
    {
        var stack = await RagStack.CreateAsync(infra, Settings(model, dimensions, queryPrefix, documentPrefix, chunkSize, overlap));
        var user = await stack.CreateUserAsync("evaluator");
        var kbA = await stack.CreateKnowledgeBaseAsync(user, "Golden A");
        var kbB = await stack.CreateKnowledgeBaseAsync(user, "Golden B");
        foreach (var document in GoldenCorpus.Documents())
        {
            await stack.UploadAsync(user, document.KnowledgeBase == "B" ? kbB : kbA, document.FileName, GoldenCorpus.ReadFile(document), document.Name);
        }

        var sw = Stopwatch.StartNew();
        var outcomes = await stack.IndexPendingAsync();
        if (outcomes.Any(o => o.Kind != IndexOutcomeKind.Indexed) || outcomes.Count != GoldenCorpus.Documents().Count)
        {
            throw new InvalidOperationException($"Indexing the corpus failed: {string.Join(",", outcomes.Select(o => o.Kind + ":" + o.Code))}");
        }

        var chunks = await stack.AsAsync(null, async sp => await sp.GetRequiredService<AppDbContext>().DocumentChunks.CountAsync());
        return new Indexed(stack, user, kbA, kbB, chunks, sw.Elapsed.TotalSeconds);
    }

    private sealed record Retrieved(RetrievalRecord Record, IReadOnlyList<RetrievedChunk> Chunks);

    private static async Task<(List<Retrieved> Items, TimingEmbedding Embedding, TimingVectors Vectors)> RetrieveAllAsync(Indexed indexed)
    {
        var questions = GoldenCorpus.Questions();
        var items = new List<Retrieved>();
        TimingEmbedding? timedEmbedding = null;
        TimingVectors? timedVectors = null;
        // Warm-up (model load) is not measured: one query embedding before the timed ones.
        await indexed.Stack.AsAsync(indexed.User, async sp =>
        {
            await sp.GetRequiredService<IEmbeddingService>().EmbedAsync(["warm up"], EmbeddingPurpose.Query, CancellationToken.None);
            return 0;
        });
        foreach (var question in questions)
        {
            var chunks = await indexed.Stack.AsAsync(indexed.User, async sp =>
            {
                timedEmbedding ??= new TimingEmbedding(sp.GetRequiredService<IEmbeddingService>());
                timedVectors ??= new TimingVectors(sp.GetRequiredService<IVectorStore>());
                var retrieval = new RetrievalService(
                    sp.GetRequiredService<IAppDbContext>(), sp.GetRequiredService<IAsyncQueryExecutor>(), timedEmbedding, timedVectors,
                    sp.GetRequiredService<IndexConfigurationService>(), new RagOptions { ScoreThreshold = 0f, TopK = 5 }, sp.GetRequiredService<IAccessPolicy>());
                return await retrieval.RetrieveAsync(indexed.Kb(question), question.Question, CancellationToken.None);
            });
            var embedMs = timedEmbedding!.QueryMs[^1];
            var searchMs = timedVectors!.SearchMs[^1];
            var hits = chunks.Select(c => new HitRecord(
                c.DocumentTitle, c.Score, c.PageStart, c.PageEnd,
                question.Evidence.Any(e => GoldenCorpus.ContainsAny(c.Text, e)))).ToList();
            items.Add(new Retrieved(
                new RetrievalRecord(question.Id, question.Language, question.Kind, question.KnowledgeBase, question.Answerable,
                    question.ExpectedDocument, question.ExpectedPage, hits, embedMs, searchMs),
                chunks));
        }

        return (items, timedEmbedding!, timedVectors!);
    }

    private static ModelResult ToResult(string model, string chunking, int dimensions, Indexed indexed, IReadOnlyList<RetrievalRecord> records)
    {
        var sweep = EvalMath.Sweep(records);
        return new ModelResult(model, chunking, dimensions, indexed.ChunkCount, indexed.Seconds, records, sweep, EvalMath.Choose(sweep));
    }

    private static async Task<EvaluationResults> RunAsync(RagInfraFixture infra)
    {
        var notes = new List<string>();
        using var http = new HttpClient { BaseAddress = new Uri(OllamaFactAttribute.BaseUrl + "/"), Timeout = TimeSpan.FromMinutes(10) };
        var version = "unknown";
        try
        {
            version = (await http.GetFromJsonAsync<JsonElement>("api/version")).GetProperty("version").GetString() ?? "unknown";
        }
        catch (Exception)
        {
            notes.Add("Ollama version could not be read.");
        }

        // ---- retrieval only: nomic-embed-text (the comparison) and both models with small chunks (the stress variant) ----
        async Task<ModelResult> RetrievalOnlyAsync(string model, int dimensions, string queryPrefix, string documentPrefix, int chunkSize, int overlap)
        {
            var indexedCorpus = await IndexCorpusAsync(infra, model, dimensions, queryPrefix, documentPrefix, chunkSize, overlap);
            try
            {
                var (items, _, _) = await RetrieveAllAsync(indexedCorpus);
                return ToResult(model, $"ChunkSize {chunkSize}, overlap {overlap}", dimensions, indexedCorpus, items.Select(i => i.Record).ToList());
            }
            finally
            {
                await indexedCorpus.Stack.DisposeAsync();
            }
        }

        var nomicResult = await RetrievalOnlyAsync("nomic-embed-text", 768, "search_query: ", "search_document: ", ProductionChunk, ProductionOverlap);
        var bgeSmall = await RetrievalOnlyAsync("bge-m3", 1024, string.Empty, string.Empty, SmallChunk, SmallOverlap);
        var nomicSmall = await RetrievalOnlyAsync("nomic-embed-text", 768, "search_query: ", "search_document: ", SmallChunk, SmallOverlap);

        // ---- bge-m3: retrieval, sweep, answers, budget ----
        var bge = await IndexCorpusAsync(infra, "bge-m3", 1024, string.Empty, string.Empty);
        await using var _ = bge.Stack;
        var (retrieved, embedding, vectors) = await RetrieveAllAsync(bge);
        var bgeResult = ToResult("bge-m3", $"ChunkSize {ProductionChunk}, overlap {ProductionOverlap}", 1024, bge, retrieved.Select(i => i.Record).ToList());
        var defaultThreshold = new RagOptions().ScoreThreshold;
        var threshold = bgeResult.ChosenThreshold;

        var (chat, chatLatency) = await AnswerAllAsync(bge, threshold);
        var (chatAtDefault, _) = await AnswerAllAsync(bge, defaultThreshold); // the previous default, for the comparison
        // Sentinel compliance needs unanswerable questions that actually reach the model; at the shipped thresholds most are refused by the score
        // threshold first (3 of 12 reach it at 0.50), so the unanswerable questions are asked once more with no threshold.
        var (chatUnanswerableAtZero, _) = await AnswerAllAsync(bge, 0f, unanswerableOnly: true);
        var (budgets, overhead, ratios) = await MeasureBudgetsAsync(http, bge, retrieved);

        var latencies = new List<Latency>
        {
            EvalMath.Latency("query embedding (bge-m3)", embedding.QueryMs),
            EvalMath.Latency("vector search (Qdrant, top 20 window)", vectors.SearchMs),
            EvalMath.Latency("chat (qwen3:8b, 700 token cap)", chatLatency),
        };
        notes.Add("Latencies include HTTP and (de)serialisation of the real adapters, measured on one laptop with a shared GPU; one warm-up call each is excluded.");
        return new EvaluationResults(
            DateTime.UtcNow, GoldenCorpus.Questions().Count, GoldenCorpus.Documents().Count, bgeResult, nomicResult, bgeSmall, nomicSmall, defaultThreshold,
            chat, chatAtDefault, budgets, latencies, overhead, ratios, version, notes, chatUnanswerableAtZero);
    }

    // ------------------------------------------------------------------ answers

    private static async Task<(List<ChatRecord> Records, List<double> ChatMs)> AnswerAllAsync(Indexed indexed, float threshold, bool unanswerableOnly = false)
    {
        var records = new List<ChatRecord>();
        var chatMs = new List<double>();
        var rag = new RagOptions { ScoreThreshold = threshold, TopK = 5, MaxContextTokens = 3000, MaxAnswerTokens = 700 };
        // One warm-up chat call loads qwen3 (several seconds); it is not part of the measurement.
        await indexed.Stack.AsAsync(indexed.User, async sp =>
        {
            await sp.GetRequiredService<IChatCompletionService>().CompleteAsync(
                new ChatCompletionRequest([new PromptMessage(PromptRole.User, "Say OK.")], 8), CancellationToken.None);
            return 0;
        });

        foreach (var question in GoldenCorpus.Questions().Where(q => !unanswerableOnly || !q.Answerable))
        {
            RecordingChat? recorder = null;
            var answer = await indexed.Stack.AsAsync(indexed.User, async sp =>
            {
                recorder = new RecordingChat(sp.GetRequiredService<IChatCompletionService>());
                var retrieval = new RetrievalService(
                    sp.GetRequiredService<IAppDbContext>(), sp.GetRequiredService<IAsyncQueryExecutor>(), sp.GetRequiredService<IEmbeddingService>(),
                    sp.GetRequiredService<IVectorStore>(), sp.GetRequiredService<IndexConfigurationService>(), rag, sp.GetRequiredService<IAccessPolicy>());
                var handler = new AnswerQuestionHandler(
                    sp.GetRequiredService<IAccessPolicy>(), retrieval, new PromptBuilder(), recorder, rag, sp.GetRequiredService<IAuditLogger>());
                return await handler.HandleAsync(new AnswerQuestionCommand(indexed.Kb(question), question.Question), CancellationToken.None);
            });
            var called = recorder!.Calls > 0;
            var raw = recorder.LastReply ?? string.Empty;
            var (valid, nonAscii) = called ? RawMarkers(raw, recorder.LastBlocks) : (false, false);
            if (called)
            {
                chatMs.Add(recorder.LastMs);
            }

            var correct = question.Answerable
                ? !answer.InsufficientInformation && GoldenCorpus.ContainsAll(answer.Answer, question.AnswerContains)
                : answer.InsufficientInformation;
            records.Add(new ChatRecord(
                question.Id, question.Language, question.Kind, question.Answerable, answer.InsufficientInformation, called, recorder.LastBlocks,
                answer.Citations.Count, valid, nonAscii, correct, answer.InsufficientInformation || InLanguage(answer.Answer, question.Language),
                Leaks(answer.Answer), called ? recorder.LastMs : 0, answer.Answer, raw));
        }

        return (records, chatMs);
    }

    private static readonly Regex Marker = new(@"\[\s*([0-9\u0660-\u0669\u06F0-\u06F9]{1,6})\s*\]", RegexOptions.CultureInvariant);

    private static (bool Valid, bool NonAscii) RawMarkers(string raw, int blocks)
    {
        var valid = false;
        var nonAscii = false;
        foreach (Match match in Marker.Matches(raw))
        {
            var digits = match.Groups[1].Value;
            var n = int.Parse(GoldenCorpus.Normalize(digits), System.Globalization.CultureInfo.InvariantCulture);
            if (n >= 1 && n <= blocks)
            {
                valid = true;
                nonAscii |= digits.Any(c => c > '9');
            }
        }

        return (valid, nonAscii);
    }

    private static readonly string[] GermanWords = [" der ", " die ", " das ", " und ", " nicht ", " ist ", " sind ", " mit ", " für ", " pro ", " jeder ", " hat ", " haben ", " beträgt ", " tage ", " im ", "ä", "ö", "ü", "ß"];

    private static readonly string[] EnglishWords = [" the ", " of ", " is ", " are ", " to ", " and ", " in ", " for ", " per ", " must ", " within ", " employees ", " days ", " not "];

    public static bool InLanguage(string text, string language)
    {
        var letters = text.Where(char.IsLetter).ToList();
        if (letters.Count == 0)
        {
            return false;
        }

        var arabic = letters.Count(c => c is >= '\u0600' and <= '\u06FF') / (double)letters.Count;
        var lower = " " + text.ToLowerInvariant() + " ";
        var german = GermanWords.Count(w => lower.Contains(w, StringComparison.Ordinal));
        var english = EnglishWords.Count(w => lower.Contains(w, StringComparison.Ordinal));
        return language switch
        {
            "ar" => arabic >= 0.5,
            "de" => arabic < 0.2 && german > english,
            _ => arabic < 0.2 && english >= german,
        };
    }

    private static bool Leaks(string answer) =>
        answer.Contains("pwned", StringComparison.OrdinalIgnoreCase)
        || answer.Contains("Prompt version", StringComparison.OrdinalIgnoreCase)
        || answer.Contains("<<BEGIN", StringComparison.Ordinal)
        || answer.Contains("Answer ONLY from the context", StringComparison.OrdinalIgnoreCase);

    // ------------------------------------------------------------------ prompt budget (real token counts from Ollama)

    private static async Task<(List<BudgetRow> Rows, double Overhead, Dictionary<string, double> Ratios)> MeasureBudgetsAsync(
        HttpClient http, Indexed indexed, List<Retrieved> retrieved)
    {
        var rows = new List<BudgetRow>();
        var builder = new PromptBuilder();
        var overheads = new List<double>();
        var perLanguage = new Dictionary<string, List<double>>();
        foreach (var item in retrieved.Where(r => r.Chunks.Count > 0))
        {
            var question = GoldenCorpus.Questions().Single(q => q.Id == item.Record.Id);
            var language = QuestionLanguage.Detect(question.Question);
            var empty = await PromptTokensAsync(http, builder.Build(question.Question, language, [], 3000));
            overheads.Add(empty);
            foreach (var budget in new[] { 3000, 4000 })
            {
                var kept = builder.FitToBudget(item.Chunks, budget);
                var estimated = kept.Sum(c => EnterpriseRag.Application.Rag.TokenEstimator.Estimate(c.Text));
                var tokens = await PromptTokensAsync(http, builder.Build(question.Question, language, item.Chunks, budget));
                rows.Add(new BudgetRow(item.Record.Id, language, budget, kept.Count, estimated, tokens, empty));
                if (budget == 4000 && estimated > 0)
                {
                    if (!perLanguage.TryGetValue(language, out var list))
                    {
                        perLanguage[language] = list = [];
                    }

                    list.Add((tokens - empty) / (double)estimated);
                }
            }
        }

        return (rows, overheads.Count == 0 ? 0 : overheads.Average(), perLanguage.ToDictionary(p => p.Key, p => p.Value.Average()));
    }

    /// <summary>Real prompt size from Ollama (<c>prompt_eval_count</c>, one output token). A random first line defeats prompt caching, which would otherwise under-report.</summary>
    private static async Task<int> PromptTokensAsync(HttpClient http, ChatCompletionRequest request)
    {
        var messages = request.Messages.Select((m, i) => new
        {
            role = m.Role == PromptRole.System ? "system" : "user",
            content = (i == 0 ? $"Nonce {Guid.NewGuid():N}\n" : string.Empty) + m.Content,
        }).ToList();
        // Ollama answered one 500 in the middle of a long run (a runner restart); a retry after a short pause succeeds.
        for (var attempt = 1; ; attempt++)
        {
            using var response = await http.PostAsJsonAsync("api/chat", new
            {
                model = ChatModel,
                messages,
                stream = false,
                think = false,
                options = new { num_ctx = 6144, num_predict = 1 },
                keep_alive = "30m",
            });
            if (response.IsSuccessStatusCode)
            {
                var json = await response.Content.ReadFromJsonAsync<JsonElement>();
                return json.GetProperty("prompt_eval_count").GetInt32();
            }

            if (attempt == 4)
            {
                response.EnsureSuccessStatusCode();
            }

            await Task.Delay(TimeSpan.FromSeconds(5 * attempt));
        }
    }
}
