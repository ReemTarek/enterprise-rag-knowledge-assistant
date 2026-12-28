using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Domain.Indexing;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Application.Indexing;

/// <summary>
/// Rebuilds the vector index when the embedding model or dimensions changed, or when the Active collection disappeared from the
/// vector store (a volume reset): every <c>Indexed</c> version that is the current version of a live document in a live
/// knowledge base is re-embedded from its stored file into a new <c>Building</c> collection (<see cref="IndexDocumentVersionHandler.ReindexAsync"/>),
/// the result is validated version by version (vector count equals chunk-row count), and only then are the configurations switched
/// in one SQL save (<see cref="IndexConfigurationService.ActivateAsync"/>) and the old one retired and its collection deleted.
/// A failed validation never activates; the next pass resumes the same Building configuration and skips versions that are already done.
/// Two embedding models never share a collection. While the rebuild runs (and until it succeeds) the Active configuration does not
/// match the live options, so queries and new ingests are refused as an index mismatch (documented trade-off: no answers during a
/// model change). It runs inside the Worker's indexing loop, which claims nothing meanwhile.
/// </summary>
public sealed class RebuildIndexHandler(
    IAppDbContext db,
    IAsyncQueryExecutor query,
    IndexConfigurationService indexes,
    IndexDocumentVersionHandler indexer,
    IVectorStore vectors,
    OllamaOptions ollama)
{
    private sealed record Source(Guid KnowledgeBaseId, Guid DocumentId, Guid VersionId);

    /// <summary>Stable reason code of the failure that ended the last unfinished pass (never a message); null after success or when nothing was needed.</summary>
    public string? LastFailureCode { get; private set; }

    /// <summary>True when the last pass started or continued a build that is not finished: the caller must not recreate the Active collection or claim work.</summary>
    public bool Pending { get; private set; }

    /// <summary>Returns true when it activated a new configuration; false when nothing was needed or the rebuild is not finished yet.</summary>
    public async Task<bool> HandleAsync(CancellationToken ct)
    {
        LastFailureCode = null;
        Pending = false;
        var active = await query.FirstOrDefaultAsync(db.IndexConfigurations.Where(c => c.Status == IndexConfigurationStatus.Active), ct);
        if (active is null)
        {
            return false; // the first configuration is created by EnsureActive, there is nothing to rebuild yet
        }

        var building = await query.FirstOrDefaultAsync(db.IndexConfigurations.Where(c => c.Status == IndexConfigurationStatus.Building), ct);
        var buildingMatchesLive = building is not null && Matches(building);
        var modelChanged = !Matches(active);
        var sources = await IndexedVersionsAsync(ct);

        var collectionMissing = !modelChanged && !buildingMatchesLive && sources.Count > 0
            && await vectors.GetCollectionAsync(active.CollectionName, ct) is null;

        if (!modelChanged && !collectionMissing && !buildingMatchesLive)
        {
            if (building is not null)
            {
                await indexes.RetireAsync(building.Id, ct); // an abandoned build for a model nobody uses any more
            }

            return false;
        }

        if (building is not null && !buildingMatchesLive)
        {
            await indexes.RetireAsync(building.Id, ct); // the model was changed again: start over
            building = null;
        }

        Pending = true;
        building ??= await indexes.BeginRebuildAsync(ct);
        var target = new ActiveIndex(building.Id, building.CollectionName, building.EmbeddingModel, building.Dimensions);
        var oldActiveId = active.Id;

        var done = new List<Source>();
        try
        {
            foreach (var source in sources)
            {
                ct.ThrowIfCancellationRequested();
                var rows = await ChunkRowsAsync(source.VersionId, target.Id, ct);
                if (rows > 0 && await vectors.CountByVersionAsync(target.Collection, source.VersionId, ct) == rows)
                {
                    done.Add(source); // finished by an earlier, interrupted pass
                    continue;
                }

                if (await indexer.ReindexAsync(source.KnowledgeBaseId, source.DocumentId, source.VersionId, target, ct) > 0)
                {
                    done.Add(source);
                }
            }

            foreach (var source in done)
            {
                var rows = await ChunkRowsAsync(source.VersionId, target.Id, ct);
                if (rows == 0 || await vectors.CountByVersionAsync(target.Collection, source.VersionId, ct) != rows)
                {
                    LastFailureCode = "rebuild_validation_failed";
                    return false; // never activate a partial index
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not OutOfMemoryException)
        {
            LastFailureCode = IndexDocumentVersionHandler.Classify(ex);
            return false;
        }

        await indexes.ActivateAsync(building.Id, ct);
        Pending = false;

        foreach (var source in done)
        {
            await MoveVersionAsync(source, building.Id, oldActiveId, ct);
        }

        try
        {
            await indexes.RetireAsync(oldActiveId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not OutOfMemoryException)
        {
            // The collection delete failed (outage): the reconcile pass deletes the collection of a recently retired configuration.
        }

        return true;
    }

    private bool Matches(IndexConfiguration config) =>
        string.Equals(config.EmbeddingModel, ollama.EmbeddingModel, StringComparison.Ordinal) && config.Dimensions == ollama.EmbeddingDimensions;

    private async Task<List<Source>> IndexedVersionsAsync(CancellationToken ct)
    {
        var rows = await query.ToListAsync(
            db.Documents
                .Where(d => d.IndexedVersionId != null && db.KnowledgeBases.Any(k => k.Id == d.KnowledgeBaseId))
                .OrderBy(d => d.CreatedAt).ThenBy(d => d.Id)
                .Select(d => new { d.KnowledgeBaseId, DocumentId = d.Id, VersionId = d.IndexedVersionId!.Value }),
            ct);
        return rows.Select(r => new Source(r.KnowledgeBaseId, r.DocumentId, r.VersionId)).ToList();
    }

    private Task<int> ChunkRowsAsync(Guid versionId, Guid configId, CancellationToken ct) =>
        query.CountAsync(db.DocumentChunks.Where(c => c.VersionId == versionId && c.IndexConfigurationId == configId), ct);

    /// <summary>Points the version at the new configuration and drops its chunk rows of the old one. Best effort: leftovers are inert metadata.</summary>
    private async Task MoveVersionAsync(Source source, Guid newConfigId, Guid oldConfigId, CancellationToken ct)
    {
        try
        {
            var document = await query.FirstOrDefaultAsync(db.Documents.Where(d => d.Id == source.DocumentId), ct);
            if (document?.Versions.FirstOrDefault(v => v.Id == source.VersionId) is { Status: DocumentVersionStatus.Indexed })
            {
                document.MarkVersionReindexed(source.VersionId, newConfigId);
                await db.SaveChangesAsync(ct);
            }

            await db.RemoveChunksOfVersionAsync(source.VersionId, oldConfigId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not OutOfMemoryException)
        {
            // See the method summary.
        }
    }
}
