using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Documents;
using EnterpriseRag.Application.Indexing;
using EnterpriseRag.Application.Rag;
using EnterpriseRag.Application.Tests.Fakes;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Domain.Indexing;
using EnterpriseRag.Domain.KnowledgeBases;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Application.Tests.Documents;

/// <summary>The purge removes vectors and chunk rows first, then objects, then rows; an unavailable vector store keeps everything for the next run.</summary>
public sealed class PurgeVectorsTests
{
    private readonly TestHarness _h = new();
    private readonly OllamaOptions _ollama = new() { EmbeddingModel = "fake-embedding", EmbeddingDimensions = 4 };
    private ActiveIndex _index = null!;
    private KnowledgeBase _kb = null!;

    private async Task InitAsync()
    {
        var owner = _h.AddUser("owner@example.com", "Owner");
        _kb = _h.AddKnowledgeBase("Docs", owner.Id);
        _index = await new IndexConfigurationService(_h.Db, _h.Query, _h.Vectors, _ollama, new RagOptions(), _h.Clock, _h.Audit)
            .EnsureActiveAsync(CancellationToken.None);
        _h.Vectors.Log.Clear();
    }

    private async Task WriteAsync(string collection, Document doc, bool active = true)
    {
        var version = doc.Versions.First();
        await _h.VectorStore.UpsertAsync(collection,
            [new VectorPoint(ChunkPointId.For(version.Id, 0), new float[4] { 1, 0, 0, 0 },
                new ChunkPayload(_kb.Id, doc.Id, version.Id, 0, active, "text", null, null, "Heading"))], CancellationToken.None);
        _h.Db.Add(DocumentChunk.Create(_kb.Id, doc.Id, version.Id, _index.Id, 0, 3, null, null, "Heading", new string('a', 64)));
    }

    private Document ExpiredDeletedDoc(string title)
    {
        var doc = _h.AddDocument(_kb.Id, title, DocumentVersionStatus.Uploaded);
        doc.Delete(_h.Clock.UtcNow);
        _h.Clock.Advance(TimeSpan.FromMinutes(_h.StorageOptions.PurgeGraceMinutes + 5));
        return doc;
    }

    [Fact]
    public async Task Purge_DeletesVectorsAndChunkRows_BeforeRowsAndObjects()
    {
        await InitAsync();
        var doc = ExpiredDeletedDoc("Gone");
        await WriteAsync(_index.Collection, doc);
        var key = doc.Versions.Single().StorageKey;
        var atVectorDelete = new List<(bool Row, bool Object, bool Chunks)>();
        _h.Vectors.Before = (op, _) =>
        {
            if (op == nameof(IVectorStore.DeleteByDocumentAsync))
            {
                atVectorDelete.Add((_h.Db.AllDocuments.Any(d => d.Id == doc.Id), _h.Storage.Objects.ContainsKey(key), _h.Db.DocumentChunks.Any(c => c.DocumentId == doc.Id)));
            }
        };

        var result = await _h.PurgeDeletedDocuments().HandleAsync(CancellationToken.None);

        Assert.Equal(1, result.DocumentsPurged);
        Assert.Equal((true, true, true), Assert.Single(atVectorDelete)); // vectors went first
        Assert.Empty(_h.VectorStore.Snapshot(_index.Collection));
        Assert.Empty(_h.Db.DocumentChunks.Where(c => c.DocumentId == doc.Id));
        Assert.False(_h.Storage.Objects.ContainsKey(key));
        Assert.DoesNotContain(_h.Db.AllDocuments, d => d.Id == doc.Id);
    }

    [Fact]
    public async Task Purge_VectorStoreDown_KeepsRowsObjectsAndChunks_AndRetriesNextRun()
    {
        await InitAsync();
        var doc = ExpiredDeletedDoc("Gone");
        await WriteAsync(_index.Collection, doc);
        var key = doc.Versions.Single().StorageKey;
        _h.VectorStore.FailWith = new DependencyUnavailableException(FailureReasonCodes.VectorStoreUnavailable);

        var down = await _h.PurgeDeletedDocuments().HandleAsync(CancellationToken.None);

        Assert.Equal(0, down.DocumentsPurged);
        Assert.True(down.Failures > 0);
        Assert.Contains(_h.Db.AllDocuments, d => d.Id == doc.Id);
        Assert.True(_h.Storage.Objects.ContainsKey(key));
        Assert.NotEmpty(_h.Db.DocumentChunks.Where(c => c.DocumentId == doc.Id));

        _h.VectorStore.FailWith = null;
        var up = await _h.PurgeDeletedDocuments().HandleAsync(CancellationToken.None);

        Assert.Equal(1, up.DocumentsPurged);
        Assert.Equal(0, up.Failures);
        Assert.Empty(_h.VectorStore.Snapshot(_index.Collection));
        Assert.DoesNotContain(_h.Db.AllDocuments, d => d.Id == doc.Id);
    }

    [Fact]
    public async Task Purge_RemovesVectorsOfSoftDeletedKnowledgeBase_AfterGrace()
    {
        await InitAsync();
        var doc = _h.AddDocument(_kb.Id, "Live document of a deleted KB", DocumentVersionStatus.Uploaded);
        var other = _h.AddKnowledgeBase("Other", _h.Db.Users.First().Id);
        var survivor = _h.AddDocument(other.Id, "Survivor", DocumentVersionStatus.Uploaded);
        await WriteAsync(_index.Collection, doc);
        _kb.MarkDeleted(_h.Clock.UtcNow);

        var early = await _h.PurgeDeletedDocuments().HandleAsync(CancellationToken.None);
        Assert.Equal(0, early.DocumentsPurged); // still inside the grace window
        Assert.Single(_h.VectorStore.Snapshot(_index.Collection));

        _h.Clock.Advance(TimeSpan.FromMinutes(_h.StorageOptions.PurgeGraceMinutes + 5));
        var result = await _h.PurgeDeletedDocuments().HandleAsync(CancellationToken.None);

        Assert.Equal(1, result.DocumentsPurged);
        Assert.Empty(_h.VectorStore.Snapshot(_index.Collection));
        Assert.Empty(_h.Db.DocumentChunks.Where(c => c.DocumentId == doc.Id));
        Assert.False(_h.Storage.Objects.ContainsKey(doc.Versions.Single().StorageKey));
        Assert.DoesNotContain(_h.Db.AllDocuments, d => d.Id == doc.Id);
        Assert.Contains(_h.Db.AllDocuments, d => d.Id == survivor.Id); // another KB is untouched
    }

    [Fact]
    public async Task Purge_CleansBuildingCollectionToo()
    {
        await InitAsync();
        _ollama.EmbeddingModel = "next-model";
        var building = await new IndexConfigurationService(_h.Db, _h.Query, _h.Vectors, _ollama, new RagOptions(), _h.Clock, _h.Audit)
            .BeginRebuildAsync(CancellationToken.None);
        var doc = ExpiredDeletedDoc("Gone");
        await WriteAsync(_index.Collection, doc);
        await WriteAsync(building.CollectionName, doc);

        await _h.PurgeDeletedDocuments().HandleAsync(CancellationToken.None);

        Assert.Empty(_h.VectorStore.Snapshot(_index.Collection));
        Assert.Empty(_h.VectorStore.Snapshot(building.CollectionName));
    }

    [Fact]
    public async Task Purge_NeverTouchesVectorsOfLiveDocuments()
    {
        await InitAsync();
        var live = _h.AddDocument(_kb.Id, "Live", DocumentVersionStatus.Uploaded);
        await WriteAsync(_index.Collection, live);
        var gone = ExpiredDeletedDoc("Gone");
        await WriteAsync(_index.Collection, gone);

        await _h.PurgeDeletedDocuments().HandleAsync(CancellationToken.None);

        var remaining = Assert.Single(_h.VectorStore.Snapshot(_index.Collection));
        Assert.Equal(live.Id, remaining.Payload.DocumentId);
    }

    [Fact]
    public async Task Purge_AlsoRemovesVectorsFromARetiredCollectionWhoseDeleteNeverSucceeded()
    {
        await InitAsync();
        var retired = IndexConfiguration.Create("old-model", 4, 700, 100, IndexConfigurationStatus.Building, _h.Clock.UtcNow);
        retired.Retire();
        _h.Db.Add(retired);
        await _h.VectorStore.EnsureCollectionAsync(retired.CollectionName, 4, CancellationToken.None);
        var doc = ExpiredDeletedDoc("Gone");
        await WriteAsync(_index.Collection, doc);
        await WriteAsync(retired.CollectionName, doc); // the old collection survived its retirement and holds the document's text

        await _h.PurgeDeletedDocuments().HandleAsync(CancellationToken.None);

        Assert.Empty(_h.VectorStore.Snapshot(retired.CollectionName));
        Assert.Empty(_h.VectorStore.Snapshot(_index.Collection));
    }

    [Fact]
    public async Task Purge_RetiredConfigurationWhoseCollectionIsAlreadyGone_IsNotAFailure()
    {
        await InitAsync();
        var retired = IndexConfiguration.Create("old-model", 4, 700, 100, IndexConfigurationStatus.Building, _h.Clock.UtcNow);
        retired.Retire();
        _h.Db.Add(retired); // its collection was deleted properly
        var doc = ExpiredDeletedDoc("Gone");

        var result = await _h.PurgeDeletedDocuments().HandleAsync(CancellationToken.None);

        Assert.Equal(0, result.Failures);
        Assert.Equal(1, result.DocumentsPurged);
    }

    [Fact]
    public async Task Purge_CountsOnlyStorageObjectsAsObjectsDeleted_NotVectorDeletions()
    {
        await InitAsync();
        var doc = ExpiredDeletedDoc("Gone");
        await WriteAsync(_index.Collection, doc);

        var result = await _h.PurgeDeletedDocuments().HandleAsync(CancellationToken.None);

        Assert.Equal(1, result.DocumentsPurged);
        Assert.Equal(doc.Versions.Count, result.ObjectsDeleted); // the single stored file; the vector deletion is not an object
    }
}
