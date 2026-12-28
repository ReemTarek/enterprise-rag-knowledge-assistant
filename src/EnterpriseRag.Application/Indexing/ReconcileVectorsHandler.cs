using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Domain.Indexing;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Application.Indexing;

/// <summary>What one reconcile pass did. Counts only: no ids, no text.</summary>
public sealed record ReconcileResult(int VersionsCleaned, int Failures);

/// <summary>
/// Repairs what a crash or a vector-store outage left behind, without ever changing SQL state (so no attempt is burned and no
/// status is lost): for documents with processing activity or a deletion inside <see cref="IngestionOptions.OrphanWindowHours"/>,
/// the vectors of every version that must not be queryable are removed or switched off, in every non-Retired collection
/// (Active and Building):
/// <list type="bullet">
/// <item>terminally failed versions (not transient, or out of attempts - this is where a stale sweep's final <c>worker_lost</c> ends up): deleted;</item>
/// <item>failed versions that wait for a retry: switched inactive (a crash after activation must not leave them queryable); kept for the retry;</item>
/// <item>older versions superseded by the document's indexed version, and deleting/deleted versions: deleted with their chunk rows;</item>
/// <item>every version of a soft-deleted document: deleted with its chunk rows (the purge repeats this after the grace window);</item>
/// <item>the collection of ANY retired index configuration that still exists (its delete failed or never ran): deleted again, however long ago it was retired.</item>
/// </list>
/// Versions being processed, the document's indexed version and never-processed versions are never touched. An outage
/// ends the pass (counted as a failure); the next pass repeats the work. Everything is idempotent. Retrieval does not rely
/// on this pass for correctness (it re-validates every hit against SQL); this keeps the index small, the TopK window clean
/// and deleted content from lingering. It must run in the same loop that claims versions (one worker): a second worker
/// claiming concurrently could have its just-activated vectors switched off.
/// </summary>
public sealed class ReconcileVectorsHandler(
    IAppDbContext db, IAsyncQueryExecutor query, IVectorStore vectors, IngestionOptions options, IDateTimeProvider clock)
{
    private const int MaxDocumentsPerPass = 500;

    private sealed record Target(Guid ConfigId, string Collection);

    public async Task<ReconcileResult> HandleAsync(CancellationToken ct)
    {
        var cutoff = clock.UtcNow.AddHours(-options.OrphanWindowHours);
        var targets = (await query.ToListAsync(
                db.IndexConfigurations.Where(c => c.Status != IndexConfigurationStatus.Retired).Select(c => new { c.Id, c.CollectionName }), ct))
            .Select(c => new Target(c.Id, c.CollectionName))
            .ToList();

        var cleaned = 0;
        var failures = 0;
        try
        {
            var documents = await query.ToListAsync(
                db.AllDocuments
                    .Where(d => (d.IsDeleted && d.DeletedAt >= cutoff)
                        || (!d.IsDeleted && d.Versions.Any(v => v.ProcessingStartedAt != null && v.ProcessingStartedAt >= cutoff)))
                    .OrderBy(d => d.Id)
                    .Take(MaxDocumentsPerPass),
                ct);

            foreach (var document in documents)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    cleaned += await ReconcileDocumentAsync(document, targets, ct);
                }
                catch (DependencyUnavailableException)
                {
                    failures++;
                    return new ReconcileResult(cleaned, failures); // the store is down: every further call would fail the same way
                }
                catch (Exception ex) when (ex is not OperationCanceledException && ex is not OutOfMemoryException)
                {
                    failures++;
                }
            }

            // EVERY retired configuration whose collection still exists, however old: a collection holds document text, and the
            // delete after retiring may have failed (outage) without anything else ever retrying it.
            var retired = await query.ToListAsync(
                db.IndexConfigurations.Where(c => c.Status == IndexConfigurationStatus.Retired).Select(c => c.CollectionName), ct);
            foreach (var collection in retired)
            {
                ct.ThrowIfCancellationRequested();
                if (await vectors.GetCollectionAsync(collection, ct) is not null)
                {
                    await vectors.DeleteCollectionAsync(collection, ct);
                }
            }
        }
        catch (Exception ex) when (ex is DependencyUnavailableException or InvalidOperationException)
        {
            failures++;
        }

        return new ReconcileResult(cleaned, failures);
    }

    private async Task<int> ReconcileDocumentAsync(Document document, List<Target> targets, CancellationToken ct)
    {
        if (document.IsDeleted)
        {
            foreach (var target in targets)
            {
                await vectors.DeleteByDocumentAsync(target.Collection, document.Id, ct);
            }

            await db.RemoveChunksOfDocumentAsync(document.Id, ct);
            return document.Versions.Count;
        }

        var cleaned = 0;
        foreach (var version in document.Versions.Where(v => v.Id != document.IndexedVersionId).ToList())
        {
            switch (Classify(document, version))
            {
                case CleanupAction.Delete:
                    foreach (var target in targets)
                    {
                        await vectors.DeleteByVersionAsync(target.Collection, version.Id, ct);
                    }

                    foreach (var configId in targets.Select(t => t.ConfigId).Concat(version.IndexConfigurationId is { } own ? [own] : []).Distinct())
                    {
                        await db.RemoveChunksOfVersionAsync(version.Id, configId, ct);
                    }

                    cleaned++;
                    break;
                case CleanupAction.Deactivate:
                    foreach (var target in targets)
                    {
                        try
                        {
                            await vectors.SetActiveAsync(target.Collection, version.Id, false, ct);
                        }
                        catch (InvalidOperationException ex) when (ex.Message == "vector_collection_missing")
                        {
                            // Nothing was ever written to this collection.
                        }
                    }

                    cleaned++;
                    break;
            }
        }

        return cleaned;
    }

    private enum CleanupAction
    {
        Keep,
        Delete,
        Deactivate,
    }

    private CleanupAction Classify(Document document, DocumentVersion version) => version.Status switch
    {
        DocumentVersionStatus.Failed when version.ProcessingAttempts == 0 => CleanupAction.Keep, // upload failure: never had vectors
        DocumentVersionStatus.Failed when version.ErrorCode is null
            || !FailureReasonCodes.IsTransient(version.ErrorCode)
            || version.ProcessingAttempts >= options.MaxAttempts => CleanupAction.Delete,
        DocumentVersionStatus.Failed => CleanupAction.Deactivate,
        DocumentVersionStatus.Indexed when document.IndexedVersionId is not null => CleanupAction.Delete, // superseded
        DocumentVersionStatus.Deleting or DocumentVersionStatus.Deleted => CleanupAction.Delete,
        _ => CleanupAction.Keep,
    };
}
