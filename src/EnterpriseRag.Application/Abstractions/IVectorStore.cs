namespace EnterpriseRag.Application.Abstractions;

/// <summary>Payload stored with a vector. There is no title: titles come from SQL so a rename is never stale.</summary>
public sealed record ChunkPayload(
    Guid KnowledgeBaseId,
    Guid DocumentId,
    Guid VersionId,
    int ChunkIndex,
    bool IsActive,
    string Text,
    int? PageStart,
    int? PageEnd,
    string? Heading);

public sealed record VectorPoint(Guid Id, float[] Vector, ChunkPayload Payload);

public sealed record VectorHit(Guid Id, float Score, ChunkPayload Payload);

/// <param name="KnowledgeBaseIds">Server-derived ids the caller may read. An empty list means "nothing readable": the store returns no hits and sends no request.</param>
/// <param name="OnlyActive">Only points whose version is the document's active (queryable) one.</param>
public sealed record VectorSearchFilter(IReadOnlyCollection<Guid> KnowledgeBaseIds, bool OnlyActive);

public sealed record VectorCollectionInfo(int Dimensions, string Distance, long PointCount);

/// <summary>
/// Vector database port (cosine similarity, one collection per embedding model and dimension). SQL stays the authority:
/// callers re-validate every hit against SQL before it reaches a prompt.
/// </summary>
/// <remarks>
/// Failure contract: an outage, timeout or 5xx throws <see cref="Common.DependencyUnavailableException"/> with
/// <see cref="Common.FailureReasonCodes.VectorStoreUnavailable"/>; a rejected request throws
/// <c>InvalidOperationException("vector_store_rejected")</c>; reading or writing a collection that does not exist
/// (for example after a volume reset) throws <c>InvalidOperationException("vector_collection_missing")</c>, whereas deletes and
/// counts on a missing collection are no-ops returning 0. Messages never contain text, vectors or addresses.
/// Every <c>collection</c> argument must satisfy <see cref="VectorCollectionName"/> (<see cref="ArgumentException"/> otherwise, nothing is sent).
/// <see cref="UpsertAsync"/> is one request: callers send bounded batches (the ingestion pipeline in Task 6 chooses the batch size); the store does not split or size-check a batch.
/// </remarks>
public interface IVectorStore
{
    /// <summary>Creates the collection (cosine) and its payload indexes if missing. An existing collection with other dimensions or distance throws <c>InvalidOperationException("vector_collection_mismatch")</c>.</summary>
    Task EnsureCollectionAsync(string collection, int dimensions, CancellationToken ct);

    /// <summary>The collection's settings, or null when it does not exist.</summary>
    Task<VectorCollectionInfo?> GetCollectionAsync(string collection, CancellationToken ct);

    /// <summary>Inserts or overwrites points by id in a single request; visible to searches when the call returns. Callers send at most the configured batch.</summary>
    Task UpsertAsync(string collection, IReadOnlyList<VectorPoint> points, CancellationToken ct);

    /// <summary>
    /// Nearest points within <paramref name="filter"/> scoring at least <paramref name="scoreThreshold"/>, best first, at most <paramref name="limit"/>.
    /// A null argument throws <see cref="ArgumentNullException"/>; <paramref name="limit"/> below 1 or a NaN/infinite threshold throws <see cref="ArgumentOutOfRangeException"/>;
    /// an empty <see cref="VectorSearchFilter.KnowledgeBaseIds"/> returns an empty list and sends no request; a query vector of the wrong dimension is rejected (<c>vector_store_rejected</c>).
    /// Hits outside the filter (another knowledge base, or inactive when <c>OnlyActive</c>) are dropped even if the backend returns them.
    /// </summary>
    Task<IReadOnlyList<VectorHit>> SearchAsync(string collection, float[] vector, VectorSearchFilter filter, int limit, float scoreThreshold, CancellationToken ct);

    /// <summary>Sets <c>IsActive</c> on every point of a version.</summary>
    Task SetActiveAsync(string collection, Guid versionId, bool isActive, CancellationToken ct);

    Task<long> CountByVersionAsync(string collection, Guid versionId, CancellationToken ct);

    Task DeleteByVersionAsync(string collection, Guid versionId, CancellationToken ct);

    Task DeleteByDocumentAsync(string collection, Guid documentId, CancellationToken ct);

    Task DeleteCollectionAsync(string collection, CancellationToken ct);
}

/// <summary>Collection names the store accepts: <c>^[a-z0-9_-]{1,64}$</c> (checked without a regex so a trailing newline cannot pass).</summary>
public static class VectorCollectionName
{
    public const int MaxLength = 64;

    public static bool IsValid(string? name)
    {
        if (string.IsNullOrEmpty(name) || name.Length > MaxLength)
        {
            return false;
        }

        foreach (var c in name)
        {
            if (!(c is >= 'a' and <= 'z' or >= '0' and <= '9' or '_' or '-'))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Throws <see cref="ArgumentException"/> (the message never echoes the value) when the name is not valid.</summary>
    public static void Validate(string? name)
    {
        if (!IsValid(name))
        {
            throw new ArgumentException("Collection name must match ^[a-z0-9_-]{1,64}$.", "collection");
        }
    }
}
