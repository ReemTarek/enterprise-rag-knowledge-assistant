using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Application.Rag;

namespace EnterpriseRag.Application.Tests.Fakes;

/// <summary>Scripted text extraction: returns <see cref="Result"/> (or throws <see cref="FailWith"/>); a hook runs while "extracting".</summary>
public sealed class FakeDocumentProcessor : IDocumentProcessor
{
    public ExtractedDocument Result { get; set; } = new([new ExtractedSection("Default text for the fake processor.", null, null)]);

    public Exception? FailWith { get; set; }

    /// <summary>Runs in the middle of extraction (for example to delete the document concurrently).</summary>
    public Action? DuringExtraction { get; set; }

    public int CallCount { get; private set; }

    public DetectedFileType? LastType { get; private set; }

    public Task<ExtractedDocument> ExtractAsync(Stream content, DetectedFileType type, CancellationToken ct)
    {
        CallCount++;
        LastType = type;
        ct.ThrowIfCancellationRequested();
        DuringExtraction?.Invoke();
        if (FailWith is not null)
        {
            throw FailWith;
        }

        return Task.FromResult(Result);
    }
}

/// <summary>Decorates a vector store so a test can throw (or react) at a chosen call, to simulate a crash or an outage in the middle of a run.</summary>
public sealed class FaultInjectingVectorStore(IVectorStore inner) : IVectorStore
{
    private readonly Dictionary<string, int> _calls = [];

    /// <summary>Called before every operation with its name and how many times it was called so far (1-based); may throw.</summary>
    public Action<string, int>? Before { get; set; }

    public int Calls(string operation) => _calls.GetValueOrDefault(operation);

    /// <summary>Every SetActive call in order: (version, isActive).</summary>
    public List<(Guid VersionId, bool IsActive)> ActiveLog { get; } = [];

    /// <summary>Every operation name in call order (for ordering assertions).</summary>
    public List<string> Log { get; } = [];

    private void Enter(string operation)
    {
        Log.Add(operation);
        _calls[operation] = _calls.GetValueOrDefault(operation) + 1;
        Before?.Invoke(operation, _calls[operation]);
    }

    public Task EnsureCollectionAsync(string collection, int dimensions, CancellationToken ct)
    {
        Enter(nameof(EnsureCollectionAsync));
        return inner.EnsureCollectionAsync(collection, dimensions, ct);
    }

    public Task<VectorCollectionInfo?> GetCollectionAsync(string collection, CancellationToken ct)
    {
        Enter(nameof(GetCollectionAsync));
        return inner.GetCollectionAsync(collection, ct);
    }

    public Task UpsertAsync(string collection, IReadOnlyList<VectorPoint> points, CancellationToken ct)
    {
        Enter(nameof(UpsertAsync));
        return inner.UpsertAsync(collection, points, ct);
    }

    public Task<IReadOnlyList<VectorHit>> SearchAsync(string collection, float[] vector, VectorSearchFilter filter, int limit, float scoreThreshold, CancellationToken ct)
    {
        Enter(nameof(SearchAsync));
        return inner.SearchAsync(collection, vector, filter, limit, scoreThreshold, ct);
    }

    public Task SetActiveAsync(string collection, Guid versionId, bool isActive, CancellationToken ct)
    {
        ActiveLog.Add((versionId, isActive));
        Enter(nameof(SetActiveAsync));
        return inner.SetActiveAsync(collection, versionId, isActive, ct);
    }

    public Task<long> CountByVersionAsync(string collection, Guid versionId, CancellationToken ct)
    {
        Enter(nameof(CountByVersionAsync));
        return inner.CountByVersionAsync(collection, versionId, ct);
    }

    public Task DeleteByVersionAsync(string collection, Guid versionId, CancellationToken ct)
    {
        Enter(nameof(DeleteByVersionAsync));
        return inner.DeleteByVersionAsync(collection, versionId, ct);
    }

    public Task DeleteByDocumentAsync(string collection, Guid documentId, CancellationToken ct)
    {
        Enter(nameof(DeleteByDocumentAsync));
        return inner.DeleteByDocumentAsync(collection, documentId, ct);
    }

    public Task DeleteCollectionAsync(string collection, CancellationToken ct)
    {
        Enter(nameof(DeleteCollectionAsync));
        return inner.DeleteCollectionAsync(collection, ct);
    }
}
