using EnterpriseRag.Application.Abstractions;

namespace EnterpriseRag.Application.Tests.Fakes;

/// <summary>
/// In-memory <see cref="IVectorStore"/> with the same observable behaviour as the Qdrant adapter (the shared contract tests
/// run against both): cosine scores, per-knowledge-base filtering where an empty list returns nothing, idempotent upserts,
/// "missing collection" errors for reads and writes and no-ops for deletes and counts.
/// </summary>
public sealed class InMemoryVectorStore : IVectorStore
{
    private sealed record Collection(int Dimensions, Dictionary<Guid, VectorPoint> Points);

    private readonly Dictionary<string, Collection> _collections = [];
    private readonly object _gate = new();
    private int _searchCalls;

    /// <summary>Searches that reached the store (an empty knowledge-base list is not counted).</summary>
    public int SearchCalls => Volatile.Read(ref _searchCalls);

    /// <summary>Every point of a collection (empty when it does not exist), for assertions.</summary>
    public IReadOnlyList<VectorPoint> Snapshot(string collection)
    {
        lock (_gate)
        {
            return _collections.TryGetValue(collection, out var c) ? c.Points.Values.OrderBy(p => p.Payload.VersionId).ThenBy(p => p.Payload.ChunkIndex).ToList() : [];
        }
    }

    /// <summary>When set, every call throws it.</summary>
    public Exception? FailWith { get; set; }

    public Task EnsureCollectionAsync(string collection, int dimensions, CancellationToken ct)
    {
        Fail();
        lock (_gate)
        {
            if (_collections.TryGetValue(collection, out var existing))
            {
                if (existing.Dimensions != dimensions)
                {
                    throw new InvalidOperationException("vector_collection_mismatch");
                }
            }
            else
            {
                _collections[collection] = new Collection(dimensions, []);
            }
        }

        return Task.CompletedTask;
    }

    public Task<VectorCollectionInfo?> GetCollectionAsync(string collection, CancellationToken ct)
    {
        Fail();
        lock (_gate)
        {
            return Task.FromResult(_collections.TryGetValue(collection, out var c)
                ? new VectorCollectionInfo(c.Dimensions, "Cosine", c.Points.Count)
                : null);
        }
    }

    public Task UpsertAsync(string collection, IReadOnlyList<VectorPoint> points, CancellationToken ct)
    {
        Fail();
        lock (_gate)
        {
            var c = Require(collection);
            foreach (var point in points)
            {
                if (point.Vector.Length != c.Dimensions)
                {
                    throw new InvalidOperationException("vector_store_rejected");
                }
            }

            foreach (var point in points)
            {
                c.Points[point.Id] = point;
            }
        }

        return Task.CompletedTask;
    }

    public Task<IReadOnlyList<VectorHit>> SearchAsync(string collection, float[] vector, VectorSearchFilter filter, int limit, float scoreThreshold, CancellationToken ct)
    {
        Fail();
        if (filter.KnowledgeBaseIds.Count == 0)
        {
            return Task.FromResult<IReadOnlyList<VectorHit>>([]);
        }

        Interlocked.Increment(ref _searchCalls);
        lock (_gate)
        {
            var c = Require(collection);
            if (vector.Length != c.Dimensions)
            {
                throw new InvalidOperationException("vector_store_rejected");
            }

            var kbs = filter.KnowledgeBaseIds.ToHashSet();
            var hits = c.Points.Values
                .Where(p => kbs.Contains(p.Payload.KnowledgeBaseId) && (!filter.OnlyActive || p.Payload.IsActive))
                .Select(p => new VectorHit(p.Id, Cosine(vector, p.Vector), p.Payload))
                .Where(h => h.Score >= scoreThreshold)
                .OrderByDescending(h => h.Score)
                .Take(limit)
                .ToList();
            return Task.FromResult<IReadOnlyList<VectorHit>>(hits);
        }
    }

    public Task SetActiveAsync(string collection, Guid versionId, bool isActive, CancellationToken ct)
    {
        Fail();
        lock (_gate)
        {
            var c = Require(collection);
            foreach (var point in c.Points.Values.Where(p => p.Payload.VersionId == versionId).ToList())
            {
                c.Points[point.Id] = point with { Payload = point.Payload with { IsActive = isActive } };
            }
        }

        return Task.CompletedTask;
    }

    public Task<long> CountByVersionAsync(string collection, Guid versionId, CancellationToken ct)
    {
        Fail();
        lock (_gate)
        {
            return Task.FromResult(_collections.TryGetValue(collection, out var c)
                ? (long)c.Points.Values.Count(p => p.Payload.VersionId == versionId)
                : 0L);
        }
    }

    public Task DeleteByVersionAsync(string collection, Guid versionId, CancellationToken ct) =>
        Delete(collection, p => p.Payload.VersionId == versionId);

    public Task DeleteByDocumentAsync(string collection, Guid documentId, CancellationToken ct) =>
        Delete(collection, p => p.Payload.DocumentId == documentId);

    public Task DeleteCollectionAsync(string collection, CancellationToken ct)
    {
        Fail();
        lock (_gate)
        {
            _collections.Remove(collection);
        }

        return Task.CompletedTask;
    }

    private Task Delete(string collection, Func<VectorPoint, bool> predicate)
    {
        Fail();
        lock (_gate)
        {
            if (_collections.TryGetValue(collection, out var c))
            {
                foreach (var id in c.Points.Values.Where(predicate).Select(p => p.Id).ToList())
                {
                    c.Points.Remove(id);
                }
            }
        }

        return Task.CompletedTask;
    }

    private Collection Require(string collection) =>
        _collections.TryGetValue(collection, out var c) ? c : throw new InvalidOperationException("vector_collection_missing");

    private void Fail()
    {
        if (FailWith is not null)
        {
            throw FailWith;
        }
    }

    private static float Cosine(float[] a, float[] b)
    {
        double dot = 0, na = 0, nb = 0;
        for (var i = 0; i < a.Length && i < b.Length; i++)
        {
            dot += a[i] * b[i];
            na += a[i] * a[i];
            nb += b[i] * b[i];
        }

        return na == 0 || nb == 0 ? 0f : (float)(dot / (Math.Sqrt(na) * Math.Sqrt(nb)));
    }
}
