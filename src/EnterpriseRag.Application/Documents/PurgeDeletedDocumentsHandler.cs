using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Domain.Indexing;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Application.Documents;

/// <summary>
/// System job (no user, no ACL) run periodically by the purge hosted service. Three sweeps, all limited to rows older
/// than <see cref="StorageOptions.PurgeGraceMinutes"/>:
/// <list type="number">
/// <item>Abandoned uploads: live documents' versions still Pending/Uploading (a crashed or killed request) are marked
/// Failed (<c>abandoned</c>) first — so a request that is somehow still running can no longer complete them (its final
/// save conflicts and compensates) — then their storage objects are deleted (idempotent).</item>
/// <item>Soft-deleted documents, and documents of knowledge bases soft-deleted longer than the grace period: the vectors (in every
/// non-Retired collection, Building included, and in a Retired one whose collection still exists) and the chunk rows go FIRST - an unavailable vector store keeps the document for the next
/// run, so no vector or heading outlives its document -, then every version's object is deleted (idempotent), then the document row and its version
/// rows are removed. A document whose objects could not all be deleted keeps its rows and is retried next run.</item>
/// <item>Conversations: those of a knowledge base soft-deleted past the same window are hard-deleted with their messages and sources, and
/// the source rows that cite a purged document go with it (the messages stay).</item>
/// </list>
/// Individual failures are counted and skipped; cancellation stops the run. Nothing with names or keys is reported or
/// logged — only counts, and audit entries carry the document or knowledge base id and counts.
/// </summary>
public sealed class PurgeDeletedDocumentsHandler(
    IAppDbContext db,
    IAsyncQueryExecutor query,
    IFileStorageService storage,
    IVectorStore vectors,
    StorageOptions options,
    IDateTimeProvider clock,
    IAuditLogger audit)
{
    public const string AbandonedErrorCode = "abandoned";


    public async Task<PurgeResult> HandleAsync(CancellationToken ct)
    {
        var cutoff = clock.UtcNow.AddMinutes(-options.PurgeGraceMinutes);
        var counters = new Counters();

        await SweepDocumentsAsync(cutoff, counters, ct);
        await SweepConversationsAsync(cutoff, counters, ct); // independent of the vector store: a document sweep that had to stop does not keep them

        return new PurgeResult(counters.DocumentsPurged, counters.ObjectsDeleted, counters.Failures, counters.ConversationsPurged);
    }

    private async Task SweepDocumentsAsync(DateTime cutoff, Counters counters, CancellationToken ct)
    {
        var abandonedIds = await query.ToListAsync(
            db.AllDocuments
                .Where(d => !d.IsDeleted && d.Versions.Any(v =>
                    (v.Status == DocumentVersionStatus.Pending || v.Status == DocumentVersionStatus.Uploading) && v.CreatedAt < cutoff))
                .Select(d => d.Id),
            ct);
        foreach (var id in abandonedIds)
        {
            ct.ThrowIfCancellationRequested();
            await RunIsolatedAsync(() => FailAbandonedVersionsAsync(id, cutoff, counters, ct), counters, ct);
        }

        var collections = await query.ToListAsync(
            db.IndexConfigurations.Where(c => c.Status != IndexConfigurationStatus.Retired).Select(c => c.CollectionName), ct);
        var deletedIds = await query.ToListAsync(
            db.AllDocuments
                .Where(d => (d.IsDeleted && d.DeletedAt < cutoff)
                    || db.AllKnowledgeBases.Any(k => k.Id == d.KnowledgeBaseId && k.IsDeleted && k.DeletedAt < cutoff))
                .Select(d => d.Id),
            ct);
        if (deletedIds.Count > 0)
        {
            try
            {
                // A retired configuration whose collection delete failed still holds document text: purge it from there too.
                var retired = await query.ToListAsync(
                    db.IndexConfigurations.Where(c => c.Status == IndexConfigurationStatus.Retired).Select(c => c.CollectionName), ct);
                foreach (var name in retired)
                {
                    if (await vectors.GetCollectionAsync(name, ct) is not null)
                    {
                        collections.Add(name);
                    }
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                counters.Failures++;
                return; // vector store down: keep every document for the next run
            }
        }

        foreach (var id in deletedIds)
        {
            ct.ThrowIfCancellationRequested();
            await RunIsolatedAsync(() => PurgeDocumentAsync(id, cutoff, collections, counters, ct), counters, ct);
        }
    }

    /// <summary>
    /// Conversations (with their messages and source rows) of a knowledge base soft-deleted longer than the grace window are hard-deleted:
    /// nobody can read them any more and their question text should not stay in SQL. Isolated per knowledge base; ids and counts only in audit.
    /// </summary>
    private async Task SweepConversationsAsync(DateTime cutoff, Counters counters, CancellationToken ct)
    {
        var knowledgeBaseIds = await query.ToListAsync(
            db.Conversations
                .Where(c => db.AllKnowledgeBases.Any(k => k.Id == c.KnowledgeBaseId && k.IsDeleted && k.DeletedAt < cutoff))
                .Select(c => c.KnowledgeBaseId)
                .Distinct(),
            ct);
        foreach (var id in knowledgeBaseIds)
        {
            ct.ThrowIfCancellationRequested();
            await RunIsolatedAsync(() => PurgeConversationsOfAsync(id, counters, ct), counters, ct);
        }
    }

    private async Task PurgeConversationsOfAsync(Guid knowledgeBaseId, Counters counters, CancellationToken ct)
    {
        var removed = await db.RemoveConversationsOfKnowledgeBaseAsync(knowledgeBaseId, ct);
        counters.ConversationsPurged += removed;
        if (removed > 0)
        {
            await audit.LogAsync(AuditActions.ConversationPurged, AuditTargets.KnowledgeBase, knowledgeBaseId.ToString(),
                new { conversations = removed }, ct);
        }
    }

    private static async Task RunIsolatedAsync(Func<Task> step, Counters counters, CancellationToken ct)
    {
        try
        {
            await step();
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            counters.Failures++;
        }
    }

    private async Task FailAbandonedVersionsAsync(Guid documentId, DateTime cutoff, Counters counters, CancellationToken ct)
    {
        var document = await query.FirstOrDefaultAsync(db.AllDocuments.Where(d => d.Id == documentId && !d.IsDeleted), ct);
        if (document is null)
        {
            return;
        }

        var abandoned = document.Versions
            .Where(v => v.Status is DocumentVersionStatus.Pending or DocumentVersionStatus.Uploading && v.CreatedAt < cutoff)
            .ToList();
        foreach (var version in abandoned)
        {
            DocumentRules.TryFailUnfinishedVersion(document, version.Id, AbandonedErrorCode);
        }

        await db.SaveChangesAsync(ct);

        foreach (var version in abandoned)
        {
            await DeleteObjectAsync(version.StorageKey, counters, ct);
        }
    }

    private async Task PurgeDocumentAsync(Guid documentId, DateTime cutoff, List<string> collections, Counters counters, CancellationToken ct)
    {
        var document = await query.FirstOrDefaultAsync(
            db.AllDocuments.Where(d => d.Id == documentId
                && ((d.IsDeleted && d.DeletedAt < cutoff)
                    || db.AllKnowledgeBases.Any(k => k.Id == d.KnowledgeBaseId && k.IsDeleted && k.DeletedAt < cutoff))), ct);
        if (document is null)
        {
            return;
        }

        // Vectors and chunk rows (the heading is document content) go before anything else: if the vector store is down this
        // throws, the document keeps its rows and objects, and the next run starts again here.
        foreach (var collection in collections)
        {
            await vectors.DeleteByDocumentAsync(collection, document.Id, ct);
        }

        await db.RemoveChunksOfDocumentAsync(document.Id, ct);
        await db.RemoveMessageSourcesOfDocumentAsync(document.Id, ct); // saved answers keep their text; the citation rows of this document go

        var allObjectsDeleted = true;
        foreach (var version in document.Versions)
        {
            allObjectsDeleted &= await DeleteObjectAsync(version.StorageKey, counters, ct);
        }

        if (!allObjectsDeleted)
        {
            return; // keep the rows so the next run retries the remaining objects
        }

        db.Remove(document);
        await db.SaveChangesAsync(ct);
        counters.DocumentsPurged++;
        await audit.LogAsync(AuditActions.DocumentPurged, AuditTargets.Document, document.Id.ToString(),
            new { versions = document.Versions.Count }, ct);
    }

    private async Task<bool> DeleteObjectAsync(string key, Counters counters, CancellationToken ct)
    {
        try
        {
            await storage.DeleteAsync(key, ct);
            counters.ObjectsDeleted++;
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            counters.Failures++;
            return false;
        }
    }

    private sealed class Counters
    {
        public int DocumentsPurged { get; set; }

        public int ObjectsDeleted { get; set; }

        public int Failures { get; set; }

        public int ConversationsPurged { get; set; }
    }
}
