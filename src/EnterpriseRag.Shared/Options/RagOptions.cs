using System.ComponentModel.DataAnnotations;

namespace EnterpriseRag.Shared.Options;

public sealed class RagOptions : IValidatableObject
{
    [Range(1, int.MaxValue)]
    public int ChunkSize { get; set; } = 700;

    [Range(0, int.MaxValue)]
    public int ChunkOverlap { get; set; } = 100;

    [Range(1, int.MaxValue)]
    public int TopK { get; set; } = 5;

    /// <summary>
    /// Minimum cosine similarity of a hit (<c>Rag__ScoreThreshold</c>). The default 0.45 is deliberately lenient: the Task 10 sweep
    /// (docs/evaluation/2026-12-phase4-results.md) favoured 0.50 with bge-m3 on a small synthetic corpus, but that value sits only
    /// about 0.03 under the lowest answerable top-1 score and loses answerable questions above about 0.53, so it is documented as a
    /// stricter option, not the default. Re-tune per corpus and model.
    /// </summary>
    [Range(0.0, 1.0)]
    public float ScoreThreshold { get; set; } = 0.45f;

    /// <summary>Longest accepted question after trimming (characters).</summary>
    [Range(1, 100_000)]
    public int MaxQuestionChars { get; set; } = 2000;

    /// <summary>Token budget (estimated, see <c>TokenEstimator</c>) of the context blocks in one prompt; chunks beyond it are dropped from the end.</summary>
    [Range(1, int.MaxValue)]
    public int MaxContextTokens { get; set; } = 3000;

    /// <summary>
    /// Retrieval asks the vector store for <c>TopK x OverfetchMultiplier</c> candidates (at most <see cref="MaxCandidates"/>) because
    /// every hit is re-validated against SQL afterwards: stale hits (a version that is active in the index but no longer the document's
    /// indexed one, a document deleted but not yet purged) must not crowd valid ones out of the window.
    /// </summary>
    [Range(1, 100)]
    public int OverfetchMultiplier { get; set; } = 4;

    /// <summary>Upper bound of the candidate window (never below <see cref="TopK"/>).</summary>
    [Range(1, 10_000)]
    public int MaxCandidates { get; set; } = 50;

    /// <summary>
    /// Output cap of one answer, sent to the chat model as Ollama <c>num_predict</c>: a runaway or looping reply must not hold one of
    /// the few chat slots for minutes. Context headroom against <c>Ai:Ollama:NumCtx</c> (6144), worst case, in REAL tokens:
    /// system rules ~350 + question (2000 characters, up to ~900 tokens in Arabic or German) + answer 700 + context blocks.
    /// <see cref="MaxContextTokens"/> is measured with the cheap <c>TokenEstimator</c>, which is optimistic for Arabic and German
    /// (up to ~1.3x too few), so 3000 estimated tokens can be ~3900 real ones: 350 + 900 + 700 + 3900 = 5850 &lt;= 6144. That is why the
    /// default context budget is 3000 and not 4000 (4000 estimated could reach ~5200 real and overflow the window).
    /// </summary>
    [Range(16, 8192)]
    public int MaxAnswerTokens { get; set; } = 700;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (ChunkOverlap >= ChunkSize)
        {
            yield return new ValidationResult(
                "ChunkOverlap must be less than ChunkSize.", [nameof(ChunkOverlap)]);
        }
    }
}
