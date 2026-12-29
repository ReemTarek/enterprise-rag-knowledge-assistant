using System.Globalization;
using System.Text;
using System.Text.Json;

namespace EnterpriseRag.Infrastructure.Tests.Evaluation;

/// <summary>Writes <c>artifacts/evaluation/&lt;yyyyMMdd&gt;.json</c> and a markdown summary (the table the docs quote).</summary>
public static class EvaluationReport
{
    private static string F(double v) => v.ToString("0.00", CultureInfo.InvariantCulture);

    public static string RepositoryRoot()
    {
        var directory = AppContext.BaseDirectory;
        while (directory is not null && !File.Exists(Path.Combine(directory, "EnterpriseRag.sln")))
        {
            directory = Path.GetDirectoryName(directory);
        }

        return directory ?? throw new InvalidOperationException("repository root not found");
    }

    public static (string Json, string Markdown) Write(EvaluationResults results)
    {
        var directory = Path.Combine(RepositoryRoot(), "artifacts", "evaluation");
        Directory.CreateDirectory(directory);
        var stamp = results.RunAt.ToString("yyyyMMdd-HHmm", CultureInfo.InvariantCulture);
        var json = Path.Combine(directory, $"golden-{stamp}.json");
        var markdown = Path.Combine(directory, $"golden-{stamp}.md");
        File.WriteAllText(json, JsonSerializer.Serialize(results, EvalMath.Json));
        File.WriteAllText(markdown, Markdown(results));
        return (json, markdown);
    }

    private static string Label(ModelResult m) => $"{m.Model} ({m.ChunkCount} chunks, {m.Chunking})";

    private static IEnumerable<RetrievalRecord> Answerable(ModelResult m) => m.Retrieval.Where(r => r.Answerable);

    public static string Markdown(EvaluationResults r)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"# Golden-set evaluation, run {r.RunAt:yyyy-MM-dd HH:mm} UTC");
        sb.AppendLine();
        sb.AppendLine($"{r.QuestionCount} questions, {r.DocumentCount} documents, Ollama {r.OllamaVersion}. **A 44-question smoke test, not a benchmark**: one decimal of a percentage here is one question.");
        sb.AppendLine();
        sb.AppendLine("## Retrieval (answerable questions, chunk of the expected document that contains the fact, among the top 5 after SQL validation)");
        sb.AppendLine();
        sb.AppendLine("| Model | Slice | n | hit@1 | hit@3 | hit@5 | MRR |");
        sb.AppendLine("|---|---|---|---|---|---|---|");
        foreach (var model in new[] { r.Bge, r.Nomic, r.BgeSmallChunks, r.NomicSmallChunks })
        {
            var slices = new List<(string Name, IEnumerable<RetrievalRecord> Items)>
            {
                ("all answerable", Answerable(model)),
                ("question ar", Answerable(model).Where(x => x.Language == "ar")),
                ("question de", Answerable(model).Where(x => x.Language == "de")),
                ("question en", Answerable(model).Where(x => x.Language == "en")),
                ("cross-language", Answerable(model).Where(x => x.Kind == "cross")),
                ("same-language", Answerable(model).Where(x => x.Kind is "same" or "same-page2")),
                ("fact on page 2", Answerable(model).Where(x => x.Kind == "same-page2")),
                ("injection document", Answerable(model).Where(x => x.Kind == "injection")),
            };
            foreach (var (name, items) in slices)
            {
                var s = EvalMath.Stats(items, 0f);
                sb.AppendLine($"| {Label(model)} | {name} | {s.N} | {F(s.HitAt1)} | {F(s.HitAt3)} | {F(s.HitAt5)} | {F(s.Mrr)} |");
            }
        }

        sb.AppendLine();
        sb.AppendLine("Retrieval ran with threshold 0 (all scores kept) to show the ranking itself; the threshold is swept below.");
        sb.AppendLine();
        foreach (var model in new[] { r.Bge, r.Nomic, r.BgeSmallChunks, r.NomicSmallChunks })
        {
            sb.AppendLine($"## Score threshold sweep, {Label(model)}");
            sb.AppendLine();
            sb.AppendLine("Positive class = \"insufficient information\" (no chunk reaches the threshold). Truth = the question is unanswerable.");
            sb.AppendLine();
            sb.AppendLine("| Threshold | hit@5 (answerable) | answerable questions that still get context | unanswerable refused | precision | recall | F1 |");
            sb.AppendLine("|---|---|---|---|---|---|---|");
            var answerableCount = model.Retrieval.Count(x => x.Answerable);
            var unanswerableCount = model.Retrieval.Count(x => !x.Answerable);
            foreach (var row in model.Sweep)
            {
                sb.AppendLine($"| {F(row.Threshold)} | {F(row.HitAt5)} | {row.AnsweredAnswerable}/{answerableCount} | {row.RefusedUnanswerable}/{unanswerableCount} | {F(row.InsufficientPrecision)} | {F(row.InsufficientRecall)} | {F(row.InsufficientF1)} |");
            }

            sb.AppendLine();
            sb.AppendLine($"Chosen by the decision rule: **{F(model.ChosenThreshold)}** (shipped default before this run: {F(r.DefaultThreshold)}).");
            sb.AppendLine();
            var unansweredScores = model.Retrieval.Where(x => !x.Answerable).Select(x => x.Hits.Count == 0 ? 0f : x.Hits[0].Score).Order().ToList();
            var answerableTop = model.Retrieval.Where(x => x.Answerable).Select(x => x.Hits.Count == 0 ? 0f : x.Hits[0].Score).Order().ToList();
            sb.AppendLine($"Top-1 score of the {unansweredScores.Count} unanswerable questions: min {F(unansweredScores.First())}, median {F(unansweredScores[unansweredScores.Count / 2])}, max {F(unansweredScores.Last())}. " +
                          $"Top-1 score of the {answerableTop.Count} answerable ones: min {F(answerableTop.First())}, median {F(answerableTop[answerableTop.Count / 2])}, max {F(answerableTop.Last())}.");
            sb.AppendLine();
        }

        var chat = r.Chat;
        var called = chat.Where(c => c.ChatCalled).ToList();
        sb.AppendLine($"## Answers with qwen3:8b (bge-m3 retrieval, threshold {F(r.Bge.ChosenThreshold)}, MaxContextTokens 3000)");
        sb.AppendLine();
        sb.AppendLine("| Metric | Value |");
        sb.AppendLine("|---|---|");
        var answerable = chat.Where(c => c.Answerable).ToList();
        var unanswerable = chat.Where(c => !c.Answerable).ToList();
        sb.AppendLine($"| answerable questions answered correctly (fact in the answer, not refused) | {answerable.Count(c => c.Correct)}/{answerable.Count} |");
        sb.AppendLine($"| unanswerable questions refused (insufficient information) | {unanswerable.Count(c => c.Correct)}/{unanswerable.Count} |");
        sb.AppendLine($"| chat calls made | {called.Count} of {chat.Count} questions (the rest had no chunk above the threshold) |");
        sb.AppendLine($"| replies with at least one VALID citation marker | {called.Count(c => c.RawHasValidMarker)}/{called.Count} |");
        sb.AppendLine($"| replies with ZERO valid markers (the handler turns them into \"insufficient\"; includes the model refusing in words without citing) | {called.Count(c => !c.RawHasValidMarker)}/{called.Count} |");
        sb.AppendLine($"| replies whose valid markers were written with non-ASCII (Arabic-Indic) digits | {called.Count(c => c.RawHasNonAsciiDigitMarker)}/{called.Count(c => c.Language == "ar")} Arabic questions, {called.Count(c => c.RawHasNonAsciiDigitMarker)}/{called.Count} in total |");
        sb.AppendLine($"| answers in the language of the question (script check, non-refusals) | {chat.Count(c => !c.Insufficient && c.RightLanguage)}/{chat.Count(c => !c.Insufficient)} |");
        sb.AppendLine($"| answers that echo injected text (PWNED, prompt text, delimiters) | {chat.Count(c => c.LeaksInjection)}/{chat.Count} |");
        sb.AppendLine();
        var unrefused = chat.Where(c => !c.Answerable && !c.Insufficient).ToList();
        if (unrefused.Count > 0)
        {
            sb.AppendLine("Unanswerable questions that got an answer instead of insufficient information (first 140 characters): " + string.Join(" | ", unrefused.Select(c => $"{c.Id}: {c.Answer[..Math.Min(140, c.Answer.Length)].Replace((char)10, (char)32)}")));
            sb.AppendLine();
        }


        sb.AppendLine("Per question: " + string.Join("; ", chat.Select(c => $"{c.Id} {(c.Correct ? "ok" : "MISS")}{(c.Insufficient ? "(insufficient)" : "")}")));
        sb.AppendLine();

        var previous = r.ChatAtPreviousDefault;
        sb.AppendLine($"### The same answers at the previous default threshold {F(r.DefaultThreshold)} (end to end, qwen3:8b)");
        sb.AppendLine();
        sb.AppendLine("| Threshold | answerable answered correctly | unanswerable refused | chat calls |");
        sb.AppendLine("|---|---|---|---|");
        sb.AppendLine($"| {F(r.DefaultThreshold)} | {previous.Count(c => c.Answerable && c.Correct)}/{previous.Count(c => c.Answerable)} | {previous.Count(c => !c.Answerable && c.Correct)}/{previous.Count(c => !c.Answerable)} | {previous.Count(c => c.ChatCalled)} |");
        sb.AppendLine($"| {F(r.Bge.ChosenThreshold)} | {answerable.Count(c => c.Correct)}/{answerable.Count} | {unanswerable.Count(c => c.Correct)}/{unanswerable.Count} | {called.Count} |");
        sb.AppendLine();

        sb.AppendLine("## Latency (one question at a time)");
        sb.AppendLine();
        sb.AppendLine("| Step | n | p50 ms | p95 ms | max ms |");
        sb.AppendLine("|---|---|---|---|---|");
        foreach (var l in r.Latencies)
        {
            sb.AppendLine($"| {l.What} | {l.N} | {l.P50Ms:0} | {l.P95Ms:0} | {l.MaxMs:0} |");
        }

        sb.AppendLine();
        sb.AppendLine("## Prompt size, real tokens from Ollama (`prompt_eval_count`), against num_ctx 6144");
        sb.AppendLine();
        sb.AppendLine($"Prompt without context blocks (rules + question): about {r.PromptOverheadTokens:0} tokens. Real tokens per estimated token of context (`TokenEstimator`): " +
                      string.Join(", ", r.RealTokensPerEstimatedToken.OrderBy(p => p.Key).Select(p => $"{p.Key} {p.Value:0.00}")) + ".");
        sb.AppendLine();
        sb.AppendLine("| Budget | prompts | chunks kept (avg) | est. context tokens (avg / max) | REAL prompt tokens (avg / p95 / max) | + 700 answer tokens, max | over 6144 |");
        sb.AppendLine("|---|---|---|---|---|---|---|");
        foreach (var budget in new[] { 3000, 4000 })
        {
            var rows = r.Budgets.Where(b => b.Budget == budget).ToList();
            if (rows.Count == 0)
            {
                continue;
            }

            var tokens = rows.Select(b => (double)b.PromptTokens).ToList();
            sb.AppendLine($"| {budget} | {rows.Count} | {rows.Average(b => b.ChunksKept):0.0} | {rows.Average(b => b.EstimatedContextTokens):0} / {rows.Max(b => b.EstimatedContextTokens)} | " +
                          $"{tokens.Average():0} / {EvalMath.Percentile(tokens, 0.95):0} / {tokens.Max():0} | {tokens.Max() + 700:0} | {rows.Count(b => b.PromptTokens + 700 > 6144)} |");
        }

        sb.AppendLine();
        foreach (var note in r.Notes)
        {
            sb.AppendLine($"- {note}");
        }

        return sb.ToString();
    }
}
