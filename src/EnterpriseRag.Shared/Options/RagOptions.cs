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
    /// Minimum cosine similarity of a hit. The initial value is a starting point; Task 10's golden-set sweep sets the measured one.
    /// </summary>
    [Range(0.0, 1.0)]
    public float ScoreThreshold { get; set; } = 0.45f;

    /// <summary>Longest accepted question after trimming (characters).</summary>
    [Range(1, 100_000)]
    public int MaxQuestionChars { get; set; } = 2000;

    /// <summary>Token budget (estimated, see <c>TokenEstimator</c>) of the context blocks in one prompt; chunks beyond it are dropped from the end.</summary>
    [Range(1, int.MaxValue)]
    public int MaxContextTokens { get; set; } = 4000;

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

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (ChunkOverlap >= ChunkSize)
        {
            yield return new ValidationResult(
                "ChunkOverlap must be less than ChunkSize.", [nameof(ChunkOverlap)]);
        }
    }
}
