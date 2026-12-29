using System.Security.Cryptography;
using System.Text;
using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Documents;
using EnterpriseRag.Application.Indexing;
using EnterpriseRag.Application.Rag;
using EnterpriseRag.Application.Tests.Fakes;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Application.Tests.Indexing;

/// <summary>Replacing a document: the old version keeps answering until the new one is Indexed, then one switch; never two active answer sources.</summary>
public sealed class ReplaceFlowTests
{
    private readonly TestHarness _h = new();
    private readonly InMemoryVectorStore _store = new();
    private readonly FaultInjectingVectorStore _vectors;
    private readonly FakeEmbeddingService _embeddings = new(16);
    private readonly FakeDocumentProcessor _processor = new();
    private readonly OllamaOptions _ollama = new() { EmbeddingModel = "fake-embedding", EmbeddingDimensions = 16 };
    private readonly RagOptions _rag = new() { ChunkSize = 20, ChunkOverlap = 4 };
    private readonly IngestionOptions _ingestion = new() { BatchSize = 2, MaxAttempts = 1 };
    private readonly Guid _kbId = Guid.NewGuid();

    public ReplaceFlowTests()
    {
        _vectors = new FaultInjectingVectorStore(_store);
        _processor.Result = new([new ExtractedSection(
            string.Join("\n\n", Enumerable.Range(0, 3).Select(i => $"Paragraph {i} has some words to fill the chunk nicely.")), null, null)]);
    }

    private IndexConfigurationService Indexes() => new(_h.Db, _h.Query, _vectors, _ollama, _rag, _h.Clock, _h.Audit);

    private IndexDocumentVersionHandler Handler() =>
        new(_h.Db, _h.Query, Indexes(), _processor, _embeddings, _vectors, _h.Storage, _rag, _ingestion, _h.Clock, _h.Audit);

    private Document Doc(Guid id) => _h.Db.AllDocuments.Single(d => d.Id == id);

    private string Collection() => _h.Db.IndexConfigurations.Single().CollectionName;

    private async Task<IngestionJob> ClaimAsync(Guid docId, Guid versionId)
    {
        await Indexes().EnsureActiveAsync(CancellationToken.None);
        Doc(docId).StartProcessing(versionId, _h.Clock.UtcNow);
        await _h.Db.SaveChangesAsync(CancellationToken.None);
        return new IngestionJob(_kbId, docId, versionId, Doc(docId).Versions.Single(v => v.Id == versionId).ProcessingAttempts);
    }

    /// <summary>What the replace handler leaves behind: a new Uploaded version with its own content hash.</summary>
    private Guid AddReplacement(Guid docId)
    {
        var doc = Doc(docId);
        var versionId = Guid.CreateVersion7();
        var key = StorageKeys.For(_kbId, docId, versionId);
        doc.AddVersion("v.pdf", DetectedFileType.Pdf, key, _h.Clock.UtcNow).Id = versionId;
        var bytes = Encoding.UTF8.GetBytes("%PDF-" + versionId);
        _h.Storage.Objects[key] = bytes;
        doc.MarkVersionUploading(versionId);
        doc.MarkVersionUploaded(versionId, Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.Length);
        _h.Db.SaveChangesAsync(CancellationToken.None).GetAwaiter().GetResult();
        return versionId;
    }

    private async Task<(Guid DocId, Guid V1)> IndexedV1Async()
    {
        var doc = _h.AddDocument(_kbId, "Policy", DocumentVersionStatus.Uploaded);
        var v1 = doc.Versions.Single().Id;
        var job = await ClaimAsync(doc.Id, v1);
        Assert.Equal(IndexOutcomeKind.Indexed, (await Handler().HandleAsync(job, CancellationToken.None)).Kind);
        return (doc.Id, v1);
    }

    private IEnumerable<Guid> ActiveVersions() =>
        _store.Snapshot(Collection()).Where(p => p.Payload.IsActive).Select(p => p.Payload.VersionId).Distinct();

    [Fact]
    public async Task Replace_Activation_SwitchesQueryableVersion_AndDeletesOldVectors()
    {
        var (docId, v1) = await IndexedV1Async();
        var v2 = AddReplacement(docId);

        await Handler().HandleAsync(await ClaimAsync(docId, v2), CancellationToken.None);

        Assert.Equal(v2, Doc(docId).IndexedVersionId);
        Assert.Equal([v2], _store.Snapshot(Collection()).Select(p => p.Payload.VersionId).Distinct()); // only v2 points remain
        Assert.Equal([v2], ActiveVersions());
        Assert.Empty(_h.Db.DocumentChunks.Where(c => c.VersionId == v1));
    }

    [Fact]
    public async Task Replace_WhileNewVersionIsProcessing_OldVersionStaysActive()
    {
        var (docId, v1) = await IndexedV1Async();
        var v2 = AddReplacement(docId);
        var job = await ClaimAsync(docId, v2);
        var seen = new List<Guid[]>();
        _vectors.Before = (op, _) =>
        {
            if (op == nameof(IVectorStore.UpsertAsync))
            {
                seen.Add(ActiveVersions().ToArray()); // observed while v2 is still being written
            }
        };

        await Handler().HandleAsync(job, CancellationToken.None);

        Assert.NotEmpty(seen);
        Assert.All(seen, active => Assert.Equal([v1], active));
        Assert.Equal([v2], ActiveVersions());
    }

    [Fact]
    public async Task Replace_NewVersionFails_OldVersionStillActive()
    {
        var (docId, v1) = await IndexedV1Async();
        var v2 = AddReplacement(docId);
        var job = await ClaimAsync(docId, v2);
        _processor.FailWith = new DocumentProcessingException(FailureReasonCodes.NoText);

        var outcome = await Handler().HandleAsync(job, CancellationToken.None);

        Assert.Equal(IndexOutcomeKind.Failed, outcome.Kind);
        Assert.Equal(v1, Doc(docId).IndexedVersionId);
        Assert.Equal([v1], ActiveVersions());
        Assert.Equal(3, await _store.CountByVersionAsync(Collection(), v1, CancellationToken.None));
        Assert.Equal(0, await _store.CountByVersionAsync(Collection(), v2, CancellationToken.None));
    }

    [Fact]
    public async Task Replace_NeverLeavesTwoVersionsActive_EvenWhenTheFinalSaveFailsAfterActivation()
    {
        var (docId, v1) = await IndexedV1Async();
        var v2 = AddReplacement(docId);
        var job = await ClaimAsync(docId, v2);
        _vectors.Before = (op, _) =>
        {
            if (op == nameof(IVectorStore.SetActiveAsync))
            {
                _h.Db.SaveFailures.Enqueue(new DependencyUnavailableException(FailureReasonCodes.DatabaseUnavailable));
            }
        };

        await Handler().HandleAsync(job, CancellationToken.None);

        Assert.Equal(v1, Doc(docId).IndexedVersionId);
        Assert.Equal([v1], ActiveVersions()); // v2 was switched off again after the failed save
    }
}
