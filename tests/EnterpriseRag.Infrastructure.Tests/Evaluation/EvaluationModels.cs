using System.Text.Json;
using System.Text.Json.Serialization;

namespace EnterpriseRag.Infrastructure.Tests.Evaluation;

public sealed record HitRecord(string? Document, float Score, int? PageStart, int? PageEnd, bool HasEvidence);

/// <summary>The unthresholded (score >= 0) top-K of one question, in rank order, after the same SQL re-validation as production.</summary>
public sealed record RetrievalRecord(
    string Id, string Language, string Kind, string KnowledgeBase, bool Answerable, string? ExpectedDocument, int? ExpectedPage,
    IReadOnlyList<HitRecord> Hits, double EmbedMs, double SearchMs)
{
    /// <summary>1-based rank of the first chunk that is of the expected document and carries the evidence (among hits with score >= <paramref name="threshold"/>), or null.</summary>
    public int? Rank(float threshold, int k)
    {
        var kept = Hits.Where(h => h.Score >= threshold).Take(k).ToList();
        for (var i = 0; i < kept.Count; i++)
        {
            if (kept[i].Document == ExpectedDocument && kept[i].HasEvidence)
            {
                return i + 1;
            }
        }

        return null;
    }

    public bool Answered(float threshold) => Hits.Any(h => h.Score >= threshold);
}

public sealed record RankStats(int N, double HitAt1, double HitAt3, double HitAt5, double Mrr);

public sealed record SweepRow(float Threshold, double HitAt5, double InsufficientPrecision, double InsufficientRecall, double InsufficientF1, int AnsweredAnswerable, int RefusedUnanswerable);

public sealed record ChatRecord(
    string Id, string Language, string Kind, bool Answerable, bool Insufficient, bool ChatCalled, int Chunks, int Citations,
    bool RawHasValidMarker, bool RawHasNonAsciiDigitMarker, bool Correct, bool RightLanguage, bool LeaksInjection, double ChatMs, string Answer, string RawReply = "");

public sealed record BudgetRow(string Id, string Language, int Budget, int ChunksKept, int EstimatedContextTokens, int PromptTokens, int OverheadTokens);

public sealed record ModelResult(
    string Model, string Chunking, int Dimensions, int ChunkCount, double IndexingSeconds,
    IReadOnlyList<RetrievalRecord> Retrieval, IReadOnlyList<SweepRow> Sweep, float ChosenThreshold);

public sealed record Latency(string What, int N, double P50Ms, double P95Ms, double MaxMs);

public sealed record EvaluationResults(
    DateTime RunAt, int QuestionCount, int DocumentCount, ModelResult Bge, ModelResult Nomic, ModelResult BgeSmallChunks, ModelResult NomicSmallChunks,
    float DefaultThreshold, IReadOnlyList<ChatRecord> Chat, IReadOnlyList<ChatRecord> ChatAtPreviousDefault, IReadOnlyList<BudgetRow> Budgets,
    IReadOnlyList<Latency> Latencies, double PromptOverheadTokens, IReadOnlyDictionary<string, double> RealTokensPerEstimatedToken,
    string OllamaVersion, IReadOnlyList<string> Notes, IReadOnlyList<ChatRecord>? ChatUnanswerableAtThresholdZero = null);

public static class EvalMath
{
    public static RankStats Stats(IEnumerable<RetrievalRecord> records, float threshold)
    {
        var list = records.ToList();
        if (list.Count == 0)
        {
            return new RankStats(0, 0, 0, 0, 0);
        }

        double At(int k) => list.Count(r => r.Rank(threshold, k) is not null) / (double)list.Count;
        var mrr = list.Average(r => r.Rank(threshold, 5) is { } rank ? 1.0 / rank : 0.0);
        return new RankStats(list.Count, At(1), At(3), At(5), mrr);
    }

    public static double Percentile(IReadOnlyList<double> values, double p)
    {
        if (values.Count == 0)
        {
            return 0;
        }

        var sorted = values.Order().ToList();
        var index = (int)Math.Ceiling(p * sorted.Count) - 1;
        return sorted[Math.Clamp(index, 0, sorted.Count - 1)];
    }

    public static Latency Latency(string what, IReadOnlyList<double> ms) =>
        new(what, ms.Count, Percentile(ms, 0.5), Percentile(ms, 0.95), ms.Count == 0 ? 0 : ms.Max());

    public static IReadOnlyList<SweepRow> Sweep(IReadOnlyList<RetrievalRecord> records)
    {
        var rows = new List<SweepRow>();
        var answerable = records.Where(r => r.Answerable).ToList();
        var unanswerable = records.Where(r => !r.Answerable).ToList();
        for (var t = 0.30f; t <= 0.7001f; t += 0.05f)
        {
            var threshold = (float)Math.Round(t, 2);
            var hit5 = answerable.Count(r => r.Rank(threshold, 5) is not null) / (double)Math.Max(1, answerable.Count);
            var tp = unanswerable.Count(r => !r.Answered(threshold));      // correctly "insufficient"
            var fp = answerable.Count(r => !r.Answered(threshold));        // answerable question wrongly given up
            var fn = unanswerable.Count(r => r.Answered(threshold));       // unanswerable question that still gets context
            var precision = tp + fp == 0 ? 1.0 : tp / (double)(tp + fp);
            var recall = tp + fn == 0 ? 1.0 : tp / (double)(tp + fn);
            var f1 = precision + recall == 0 ? 0 : 2 * precision * recall / (precision + recall);
            rows.Add(new SweepRow(threshold, hit5, precision, recall, f1, answerable.Count(r => r.Answered(threshold)), tp));
        }

        return rows;
    }

    /// <summary>
    /// Decision rule (recorded in docs/RAG_PIPELINE.md): among thresholds whose hit@5 is not below the hit@5 of the lowest threshold,
    /// take the best insufficient-path F1, then the MIDDLE of the contiguous plateau of that best value (a single lucky point on 44
    /// questions is not a result; the middle of a plateau is the most robust choice), rounded to 0.05.
    /// </summary>
    public static float Choose(IReadOnlyList<SweepRow> sweep)
    {
        var floor = sweep[0].HitAt5;
        var eligible = sweep.Where(r => r.HitAt5 >= floor - 1e-9).ToList();
        var best = eligible.Max(r => r.InsufficientF1);
        var plateau = eligible.Where(r => Math.Abs(r.InsufficientF1 - best) < 1e-9).ToList();
        var middle = plateau[(plateau.Count - 1) / 2];
        return middle.Threshold;
    }

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { WriteIndented = true, Converters = { new JsonStringEnumConverter() } };
}
