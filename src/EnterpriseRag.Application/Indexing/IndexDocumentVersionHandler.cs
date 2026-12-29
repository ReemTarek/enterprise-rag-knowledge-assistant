using System.Security.Cryptography;
using System.Text;
using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Rag;
using EnterpriseRag.Domain.Common;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Domain.Indexing;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Application.Indexing;

/// <summary>
/// Indexes one claimed version: open the stored object, extract, normalize, chunk, embed, write inactive vectors, record the
/// chunk rows and mark the version Indexed, then make it the queryable version and retire what it replaces. Safe to run again
/// for the same version after a crash: point ids are deterministic (<see cref="ChunkPointId"/>), leftovers of an earlier run are
/// removed before writing, vectors only turn active when the version is about to become the document's indexed version, and the
/// active index configuration is checked against the live options at the start of EVERY run (<see cref="IndexConfigurationService.GetActiveAsync"/>).
/// Every failure becomes a stable reason code (never a message); text never reaches logs or audit entries.
/// </summary>
/// <remarks>
/// Deliberate deviation from the plan's step order: vectors are activated BEFORE the version is marked Indexed (only when it
/// will move the pointer), not after. The other order has a crash window where SQL says Indexed but the vectors are inactive
/// and nothing would ever run the version again; with this order the worst case is vectors that are active while SQL still says
/// Processing, which is harmless because every hit is re-validated against SQL (the document's indexed version) and the run is
/// repeated by the stale sweep, which rewrites the points inactive and activates them again.
/// </remarks>
public sealed class IndexDocumentVersionHandler(
    IAppDbContext db,
    IAsyncQueryExecutor query,
    IndexConfigurationService indexes,
    IDocumentProcessor processor,
    IEmbeddingService embeddings,
    IVectorStore vectors,
    IFileStorageService storage,
    RagOptions rag,
    IngestionOptions options,
    IDateTimeProvider clock,
    IAuditLogger audit)
{
    private const int SaveAttempts = 3;
    private static readonly TimeSpan MaxBackoff = TimeSpan.FromHours(24);

    public async Task<IndexOutcome> HandleAsync(IngestionJob job, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(job);
        if (await LoadOwnedAsync(job, ct) is null)
        {
            return await SettleLostRunAsync(job, null, ct);
        }

        ActiveIndex? index = null;
        try
        {
            index = await indexes.GetActiveAsync(ct);
            return await RunAsync(job, index, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // shutdown: the version stays Processing and the stale sweep hands it out again
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            return await FailAsync(job, index, Classify(ex), ct);
        }
    }

    private async Task<IndexOutcome> RunAsync(IngestionJob job, ActiveIndex index, CancellationToken ct)
    {
        var owned = await LoadOwnedAsync(job, ct);
        if (owned is null)
        {
            return await SettleLostRunAsync(job, index, ct);
        }

        var version = owned.Version;
        var fileType = version.FileType;
        var storageKey = version.StorageKey;

        var (chunks, warning) = await PrepareChunksAsync(storageKey, fileType, ct);
        if (!await TouchAsync(job, ct))
        {
            return await SettleLostRunAsync(job, index, ct);
        }

        var vectorsByChunk = await EmbedAsync(chunks, () => TouchAsync(job, ct), ct);
        if (vectorsByChunk is null)
        {
            return await SettleLostRunAsync(job, index, ct);
        }

        // Leftovers of an earlier, possibly longer run are removed first, so a retry never leaves higher chunk indexes behind.
        await vectors.DeleteByVersionAsync(index.Collection, job.VersionId, ct);
        for (var start = 0; start < chunks.Count; start += options.BatchSize)
        {
            var batch = new List<VectorPoint>();
            for (var i = start; i < Math.Min(start + options.BatchSize, chunks.Count); i++)
            {
                batch.Add(ToPoint(job.KnowledgeBaseId, job.DocumentId, job.VersionId, chunks[i], vectorsByChunk[i], isActive: false));
            }

            await vectors.UpsertAsync(index.Collection, batch, ct);
            if (!await TouchAsync(job, ct))
            {
                return await SettleLostRunAsync(job, index, ct);
            }
        }

        return await CompleteAsync(job, index, chunks, warning, ct);
    }

    /// <summary>Open the stored object, extract, normalize and chunk. No chunks means no text.</summary>
    private async Task<(List<TextChunk> Chunks, string? Warning)> PrepareChunksAsync(string storageKey, DetectedFileType fileType, CancellationToken ct)
    {
        var extracted = await ExtractAsync(storageKey, fileType, ct);
        var sections = extracted.Sections
            .Select(s => s with { Text = TextNormalizer.Normalize(s.Text) })
            .Where(s => s.Text.Length > 0)
            .ToList();
        var chunks = Chunker.Split(sections, rag.ChunkSize, rag.ChunkOverlap);
        if (chunks.Count == 0)
        {
            throw new DocumentProcessingException(FailureReasonCodes.NoText);
        }

        return (chunks.ToList(), ArabicTextQuality.Assess(fileType, sections.Select(x => x.Text)));
    }

    /// <summary>
    /// Re-embeds one already Indexed version of a live document into <paramref name="target"/> (the Building collection of a
    /// rebuild): same extraction, chunking and point ids as indexing, points written ACTIVE (the collection is not queried until it
    /// is activated), chunk rows replaced under the target configuration. Never changes the version's status or the document's
    /// pointer. Returns the chunk count, or 0 when the version is no longer the document's indexed version (deleted or replaced
    /// meanwhile: nothing to carry over). Failures are thrown (reason code via <see cref="Classify"/>).
    /// </summary>
    public async Task<int> ReindexAsync(Guid knowledgeBaseId, Guid documentId, Guid versionId, ActiveIndex target, CancellationToken ct)
    {
        var document = await query.FirstOrDefaultAsync(db.Documents.Where(d => d.Id == documentId && d.KnowledgeBaseId == knowledgeBaseId), ct);
        var version = document?.Versions.FirstOrDefault(v => v.Id == versionId);
        if (document is null || version is null || document.IndexedVersionId != versionId || version.Status != DocumentVersionStatus.Indexed)
        {
            return 0;
        }

        var (chunks, _) = await PrepareChunksAsync(version.StorageKey, version.FileType, ct);
        var vectorsByChunk = await EmbedAsync(chunks, () => Task.FromResult(true), ct) ?? throw new InvalidOperationException("embedding_count_mismatch");
        await vectors.DeleteByVersionAsync(target.Collection, versionId, ct);
        for (var start = 0; start < chunks.Count; start += options.BatchSize)
        {
            var batch = new List<VectorPoint>();
            for (var i = start; i < Math.Min(start + options.BatchSize, chunks.Count); i++)
            {
                batch.Add(ToPoint(knowledgeBaseId, documentId, versionId, chunks[i], vectorsByChunk[i], isActive: true));
            }

            await vectors.UpsertAsync(target.Collection, batch, ct);
        }

        await db.RemoveChunksOfVersionAsync(versionId, target.Id, ct);
        foreach (var chunk in chunks)
        {
            db.Add(DocumentChunk.Create(
                knowledgeBaseId, documentId, versionId, target.Id, chunk.Index, chunk.TokenCount,
                chunk.PageStart, chunk.PageEnd, Truncate(chunk.Heading, DocumentChunk.MaxHeadingLength), Sha256Hex(chunk.Text)));
        }

        await db.SaveChangesAsync(ct);
        return chunks.Count;
    }

    private async Task<IndexOutcome> CompleteAsync(
        IngestionJob job, ActiveIndex index, IReadOnlyList<TextChunk> chunks, string? warning, CancellationToken ct)
    {
        var activated = false;
        for (var attempt = 1; ; attempt++)
        {
            var owned = await LoadOwnedAsync(job, ct);
            if (owned is null)
            {
                return await SettleLostRunAsync(job, index, ct);
            }

            var document = owned.Document;
            var willBeIndexed = document.IndexedVersionId is not { } indexedId
                || owned.Version.VersionNumber > document.Versions.First(v => v.Id == indexedId).VersionNumber;
            if (willBeIndexed && !activated)
            {
                await vectors.SetActiveAsync(index.Collection, job.VersionId, true, ct);
                activated = true;
            }

            await db.RemoveChunksOfVersionAsync(job.VersionId, index.Id, ct);
            foreach (var chunk in chunks)
            {
                db.Add(DocumentChunk.Create(
                    job.KnowledgeBaseId, job.DocumentId, job.VersionId, index.Id, chunk.Index, chunk.TokenCount,
                    chunk.PageStart, chunk.PageEnd, Truncate(chunk.Heading, DocumentChunk.MaxHeadingLength), Sha256Hex(chunk.Text)));
            }

            var previous = document.MarkVersionIndexed(job.VersionId, index.Id, chunks.Count, warning);
            var isIndexedVersion = document.IndexedVersionId == job.VersionId;
            var olderVersions = document.Versions
                .Where(v => v.Id != job.VersionId && v.VersionNumber < document.Versions.First(x => x.Id == document.IndexedVersionId).VersionNumber)
                .Where(v => v.ProcessingAttempts > 0 && v.Status is DocumentVersionStatus.Indexed or DocumentVersionStatus.Failed or DocumentVersionStatus.Deleting or DocumentVersionStatus.Deleted)
                .Select(v => (v.Id, ConfigId: v.IndexConfigurationId ?? index.Id))
                .ToList();

            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (ConflictException) when (attempt < SaveAttempts)
            {
                continue; // someone else touched the aggregate (rename, another run): reload and try again
            }

            return await FinishAsync(job, index, chunks.Count, isIndexedVersion, previous, olderVersions, ct);
        }
    }

    private async Task<IndexOutcome> FinishAsync(
        IngestionJob job, ActiveIndex index, int chunkCount, bool isIndexedVersion, Guid? previous,
        List<(Guid Id, Guid ConfigId)> older, CancellationToken ct)
    {
        if (!isIndexedVersion)
        {
            // A newer version was indexed first: this one never becomes queryable, so it keeps nothing.
            await DiscardAsync(index, job.VersionId, index.Id, ct);
            await audit.LogAsync(AuditActions.DocumentIndexed, AuditTargets.Document, job.DocumentId.ToString(),
                new { job.VersionId, Chunks = chunkCount, Superseded = true }, ct);
            return new IndexOutcome(IndexOutcomeKind.Skipped, ChunkCount: chunkCount);
        }

        if (previous is { } previousId)
        {
            await vectors.SetActiveAsync(index.Collection, previousId, false, ct);
        }

        // Idempotent supersede rule: every older version that is not being processed right now loses its vectors and chunk rows.
        foreach (var (id, configId) in older)
        {
            await DiscardAsync(index, id, configId, ct);
        }

        await audit.LogAsync(AuditActions.DocumentIndexed, AuditTargets.Document, job.DocumentId.ToString(),
            new { job.VersionId, Chunks = chunkCount }, ct);
        return new IndexOutcome(IndexOutcomeKind.Indexed, ChunkCount: chunkCount);
    }

    private async Task<ExtractedDocument> ExtractAsync(string storageKey, DetectedFileType type, CancellationToken ct)
    {
        Stream stream;
        try
        {
            stream = await storage.OpenReadAsync(storageKey, ct);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new DocumentProcessingException(FailureReasonCodes.ExtractionFailed);
        }

        await using (stream)
        {
            return await processor.ExtractAsync(stream, type, ct);
        }
    }

    private async Task<List<float[]>?> EmbedAsync(IReadOnlyList<TextChunk> chunks, Func<Task<bool>> stillOwned, CancellationToken ct)
    {
        var result = new List<float[]>(chunks.Count);
        foreach (var batch in chunks.Chunk(options.BatchSize))
        {
            var vectorsOfBatch = await embeddings.EmbedAsync(batch.Select(c => c.Text).ToList(), EmbeddingPurpose.Document, ct);
            if (vectorsOfBatch.Count != batch.Length)
            {
                throw new InvalidOperationException("embedding_count_mismatch");
            }

            if (vectorsOfBatch.Any(v => v.Length != embeddings.Dimensions))
            {
                throw new InvalidOperationException("embedding_dimension_mismatch");
            }

            result.AddRange(vectorsOfBatch);
            if (!await stillOwned())
            {
                return null;
            }
        }

        return result;
    }

    private static VectorPoint ToPoint(Guid knowledgeBaseId, Guid documentId, Guid versionId, TextChunk chunk, float[] vector, bool isActive) =>
        new(ChunkPointId.For(versionId, chunk.Index), vector, new ChunkPayload(
            knowledgeBaseId, documentId, versionId, chunk.Index, isActive, chunk.Text,
            chunk.PageStart, chunk.PageEnd, Truncate(chunk.Heading, DocumentChunk.MaxHeadingLength)));

    private async Task<IndexOutcome> FailAsync(IngestionJob job, ActiveIndex? index, string code, CancellationToken ct)
    {
        for (var attempt = 1; ; attempt++)
        {
            var owned = await LoadOwnedAsync(job, ct);
            if (owned is null)
            {
                return await SettleLostRunAsync(job, index, ct);
            }

            var now = clock.UtcNow;
            DateTime? nextAttempt = FailureReasonCodes.IsTransient(code) && job.Attempt < options.MaxAttempts
                ? now + Backoff(job.Attempt)
                : null;
            owned.Document.FailProcessing(job.VersionId, code, nextAttempt);
            try
            {
                await db.SaveChangesAsync(ct);
            }
            catch (ConflictException) when (attempt < SaveAttempts)
            {
                continue;
            }

            if (index is not null)
            {
                if (nextAttempt is null)
                {
                    await DiscardAsync(index, job.VersionId, index.Id, ct); // final: leave no vectors behind
                }
                else
                {
                    await DeactivateAsync(index, job.VersionId, ct); // retry later: the points must not stay queryable meanwhile
                }
            }

            await audit.LogAsync(AuditActions.DocumentIndexFailed, AuditTargets.Document, job.DocumentId.ToString(),
                new { job.VersionId, Code = code, job.Attempt }, ct);
            return new IndexOutcome(IndexOutcomeKind.Failed, code);
        }
    }

    private TimeSpan Backoff(int attempt)
    {
        var factor = Math.Pow(2, Math.Clamp(attempt - 1, 0, 30));
        var seconds = options.RetryBackoffSeconds * factor;
        return seconds >= MaxBackoff.TotalSeconds ? MaxBackoff : TimeSpan.FromSeconds(seconds);
    }

    /// <summary>
    /// This run no longer owns the version. When the document was deleted (or the version is being deleted) the vectors and chunk
    /// rows this run wrote are removed and the status is left to the delete flow; when another run owns it (the sweep re-queued
    /// it) nothing is touched, because the points belong to that run now.
    /// </summary>
    private async Task<IndexOutcome> SettleLostRunAsync(IngestionJob job, ActiveIndex? index, CancellationToken ct)
    {
        var state = await LoadAsync(job, ct);
        var gone = state is null || state.Document.IsDeleted || state.Version.Status is DocumentVersionStatus.Deleting or DocumentVersionStatus.Deleted;
        if (gone && index is not null)
        {
            await DiscardAsync(index, job.VersionId, index.Id, ct);
        }

        return new IndexOutcome(IndexOutcomeKind.Skipped);
    }

    /// <summary>Best-effort removal of one version's vectors and chunk rows; a vector-store outage here must not hide the real outcome.</summary>
    private async Task DiscardAsync(ActiveIndex index, Guid versionId, Guid configId, CancellationToken ct)
    {
        try
        {
            await vectors.DeleteByVersionAsync(index.Collection, versionId, ct);
            await db.RemoveChunksOfVersionAsync(versionId, configId, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not OutOfMemoryException)
        {
            // The points are inactive (never queryable) and are overwritten or removed by a later run; nothing to report.
        }
    }

    /// <summary>
    /// Best-effort: switches a failed run's points off (this run may have activated them just before its final save failed).
    /// An outage here is repaired by the reconcile pass; the SQL state change that was already saved is never undone.
    /// </summary>
    private async Task DeactivateAsync(ActiveIndex index, Guid versionId, CancellationToken ct)
    {
        try
        {
            await vectors.SetActiveAsync(index.Collection, versionId, false, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException && ex is not OutOfMemoryException)
        {
            // Nothing written yet (missing collection) or the store is down: reconcile deactivates it later.
        }
    }

    private async Task<bool> TouchAsync(IngestionJob job, CancellationToken ct)
    {
        var owned = await LoadOwnedAsync(job, ct);
        if (owned is null)
        {
            return false;
        }

        owned.Document.TouchProcessing(job.VersionId, clock.UtcNow);
        try
        {
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (ConflictException)
        {
            return await LoadOwnedAsync(job, ct) is not null; // the row moved under us: still ours only if it is still Processing as this attempt
        }
    }

    private sealed record Loaded(Document Document, DocumentVersion Version);

    private async Task<Loaded?> LoadAsync(IngestionJob job, CancellationToken ct)
    {
        var document = await query.FirstOrDefaultAsync(
            db.AllDocuments.Where(d => d.Id == job.DocumentId && d.KnowledgeBaseId == job.KnowledgeBaseId), ct);
        var version = document?.Versions.FirstOrDefault(v => v.Id == job.VersionId);
        return document is null || version is null ? null : new Loaded(document, version);
    }

    /// <summary>The version if it is still Processing, this run's attempt, and its document is live.</summary>
    private async Task<Loaded?> LoadOwnedAsync(IngestionJob job, CancellationToken ct)
    {
        var state = await LoadAsync(job, ct);
        return state is { Document.IsDeleted: false, Version.Status: DocumentVersionStatus.Processing }
            && state.Version.ProcessingAttempts == job.Attempt
                ? state
                : null;
    }

    /// <summary>Maps any failure to a stable, safe reason code. Messages are inspected for adapter codes only, never echoed.</summary>
    internal static string Classify(Exception ex) => ex switch
    {
        DocumentProcessingException e => e.ReasonCode,
        IndexMismatchException => FailureReasonCodes.IndexMismatch,
        DependencyUnavailableException e when FailureReasonCodes.IsTransient(e.Code) => e.Code,
        DependencyUnavailableException => FailureReasonCodes.EmbeddingUnavailable,
        InvalidOperationException e => e.Message switch
        {
            "embedding_count_mismatch" => FailureReasonCodes.EmbeddingUnavailable,
            "embedding_dimension_mismatch" or "vector_collection_missing" or "vector_collection_mismatch" => FailureReasonCodes.IndexMismatch,
            "vector_store_response_invalid" => FailureReasonCodes.VectorStoreUnavailable,
            _ => FailureReasonCodes.Unexpected,
        },
        FileNotFoundException or DirectoryNotFoundException => FailureReasonCodes.ExtractionFailed,
        TimeoutException => FailureReasonCodes.Timeout,
        _ => FailureReasonCodes.Unexpected,
    };

    private static string? Truncate(string? value, int max) => value is { Length: > 0 } && value.Length > max ? value[..max] : value;

    private static string Sha256Hex(string text) => Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(text)));
}
