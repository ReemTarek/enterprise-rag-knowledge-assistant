using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Indexing;
using EnterpriseRag.Application.Security;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Application.Answers;

/// <summary>One validated chunk. Title and version number come from SQL; text comes from the vector payload (the only copy of it).</summary>
public sealed record RetrievedChunk(
    Guid ChunkId, Guid DocumentId, string DocumentTitle, Guid VersionId, int VersionNumber, string Text,
    int? PageStart, int? PageEnd, string? Heading, float Score, int ChunkIndex = 0);

/// <summary>
/// Finds the chunks a caller may answer from. The vector index is a search aid, not an authority:
/// <list type="number">
/// <item>The knowledge base must be one the CALLER can read, computed from <see cref="IAccessPolicy"/> (membership in SQL, live
/// knowledge bases only); otherwise nothing is embedded or searched and the result is empty. The id from the request is never used
/// as a filter on its own.</item>
/// <item>The search uses the stored collection of the active index configuration (<see cref="IndexConfigurationService.GetActiveAsync"/>:
/// a model or dimension mismatch or a running rebuild throws <see cref="IndexMismatchException"/>, vectors of two models are never mixed),
/// a server-side filter of exactly that knowledge base plus the active flag, and a candidate window wider than TopK.</item>
/// <item>EVERY hit is then checked against SQL: the document is live and in that knowledge base, <c>IndexedVersionId</c> equals the hit's
/// version, and that version is <c>Indexed</c>. A crash can leave two versions of a document, or a flagged one, active in the index; a
/// deleted document's vectors can linger until the purge. Hits that fail are dropped, and only then is the list cut to TopK.</item>
/// </list>
/// Nothing here logs or audits; exceptions carry codes only, never the question.
/// </summary>
public sealed class RetrievalService(
    IAppDbContext db,
    IAsyncQueryExecutor query,
    IEmbeddingService embeddings,
    IVectorStore vectors,
    IndexConfigurationService index,
    RagOptions rag,
    IAccessPolicy policy)
{
    public async Task<IReadOnlyList<RetrievedChunk>> RetrieveAsync(Guid knowledgeBaseId, string question, CancellationToken ct)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(question);

        // The filter is derived from what this caller may read, never from the request alone.
        var accessible = await policy.AccessibleKnowledgeBaseIdsAsync(ct);
        if (!accessible.Contains(knowledgeBaseId))
        {
            return [];
        }

        // Nothing indexed here yet (an empty or still-uploading knowledge base, or a fresh system before the first index exists):
        // nothing to find, and no reason to embed the question or to demand an index.
        if (!await query.AnyAsync(db.Documents.Where(d => d.KnowledgeBaseId == knowledgeBaseId && d.IndexedVersionId != null), ct))
        {
            return [];
        }

        var active = await index.GetActiveAsync(ct);
        var vector = (await embeddings.EmbedAsync([question], EmbeddingPurpose.Query, ct)).Single();

        var window = Math.Max(rag.TopK, (int)Math.Min((long)rag.TopK * rag.OverfetchMultiplier, rag.MaxCandidates));
        var hits = await vectors.SearchAsync(
            active.Collection, vector, new VectorSearchFilter([knowledgeBaseId], OnlyActive: true), window, rag.ScoreThreshold, ct);
        var candidates = hits
            .Where(h => h.Payload.KnowledgeBaseId == knowledgeBaseId && h.Score >= rag.ScoreThreshold)
            .OrderByDescending(h => h.Score)
            .DistinctBy(h => h.Id)
            .ToList();
        if (candidates.Count == 0)
        {
            return [];
        }

        var documentIds = candidates.Select(h => h.Payload.DocumentId).Distinct().ToList();
        var documents = (await query.ToListAsync(
                db.Documents.Where(d => documentIds.Contains(d.Id) && d.KnowledgeBaseId == knowledgeBaseId), ct))
            .ToDictionary(d => d.Id);

        var result = new List<RetrievedChunk>();
        foreach (var hit in candidates)
        {
            if (!documents.TryGetValue(hit.Payload.DocumentId, out var document)
                || document.IsDeleted
                || document.IndexedVersionId != hit.Payload.VersionId)
            {
                continue;
            }

            var version = document.Versions.FirstOrDefault(v => v.Id == hit.Payload.VersionId);
            if (version is not { Status: DocumentVersionStatus.Indexed })
            {
                continue;
            }

            result.Add(new RetrievedChunk(
                hit.Id, document.Id, document.Title, version.Id, version.VersionNumber, hit.Payload.Text,
                hit.Payload.PageStart, hit.Payload.PageEnd, hit.Payload.Heading, hit.Score, hit.Payload.ChunkIndex));
            if (result.Count == rag.TopK)
            {
                break;
            }
        }

        return result;
    }
}
