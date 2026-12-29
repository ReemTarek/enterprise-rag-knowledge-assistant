namespace EnterpriseRag.Application.Indexing;

/// <summary>One claimed version to index. <paramref name="Attempt"/> is the 1-based number of this run (already counted and saved when claimed).</summary>
public sealed record IngestionJob(Guid KnowledgeBaseId, Guid DocumentId, Guid VersionId, int Attempt);

/// <summary>How a run ended. Never carries text; <see cref="Code"/> is a <see cref="Common.FailureReasonCodes"/> value for <see cref="Failed"/>.</summary>
public enum IndexOutcomeKind
{
    Indexed,
    Failed,

    /// <summary>Nothing to do or nothing was kept: the document or version is gone, deleted or no longer being processed by this run.</summary>
    Skipped,
}

public sealed record IndexOutcome(IndexOutcomeKind Kind, string? Code = null, int ChunkCount = 0);
