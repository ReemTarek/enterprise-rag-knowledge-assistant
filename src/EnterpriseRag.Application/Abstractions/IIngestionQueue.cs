using EnterpriseRag.Application.Indexing;

namespace EnterpriseRag.Application.Abstractions;

/// <summary>
/// The work queue of the Worker, backed by SQL (no broker). Claiming is an optimistic row-version update, so two claimers
/// never get the same version.
/// </summary>
public interface IIngestionQueue
{
    /// <summary>
    /// Claims the oldest eligible version, moves it to Processing and saves BEFORE returning (the attempt is counted before any
    /// parsing starts, so a document that crashes the process still ends Failed after the maximum attempts). Eligible: an
    /// Uploaded version, or a Failed one with content, a transient code, attempts left and a due <c>NextAttemptAt</c>, in a live
    /// document of a live knowledge base. Returns null when nothing is eligible.
    /// </summary>
    Task<IngestionJob?> ClaimNextAsync(DateTime utcNow, CancellationToken ct);

    /// <summary>
    /// Fails every Processing version whose last sign of life is older than <paramref name="claimTimeout"/> with
    /// <c>worker_lost</c> (retryable at once while attempts remain). Returns how many were failed.
    /// </summary>
    Task<int> RequeueStaleAsync(DateTime utcNow, TimeSpan claimTimeout, CancellationToken ct);
}
