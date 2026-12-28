using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Indexing;
using EnterpriseRag.Application.Rag;
using EnterpriseRag.Application.Tests.Fakes;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Domain.Indexing;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Application.Tests.Indexing;

/// <summary>
/// The reconcile pass repairs what a crash or a vector-store outage left behind: vectors of versions that must not be queryable
/// (terminally failed, superseded, deleted) and active vectors of versions that are only waiting for a retry. SQL is never
/// changed by it, and an outage only means "try again next pass".
/// </summary>
public sealed class ReconcileVectorsTests
{
    private readonly TestHarness _h = new();
    private readonly InMemoryVectorStore _store = new();
    private readonly OllamaOptions _ollama = new() { EmbeddingModel = "fake-embedding", EmbeddingDimensions = 4 };
    private readonly RagOptions _rag = new();
    private readonly IngestionOptions _ingestion = new() { MaxAttempts = 3, OrphanWindowHours = 72 };
    private readonly Guid _kbId = Guid.NewGuid();
    private ActiveIndex _index = null!;

    private async Task InitAsync()
    {
        var indexes = new IndexConfigurationService(_h.Db, _h.Query, _store, _ollama, _rag, _h.Clock, _h.Audit);
        _index = await indexes.EnsureActiveAsync(CancellationToken.None);
    }

    private ReconcileVectorsHandler Handler() => new(_h.Db, _h.Query, _store, _ingestion, _h.Clock);

    private Document Doc(Guid id) => _h.Db.AllDocuments.Single(d => d.Id == id);

    private DocumentVersion Version(Guid docId, Guid versionId) => Doc(docId).Versions.Single(v => v.Id == versionId);

    private async Task WriteAsync(string collection, Document doc, Guid versionId, bool active, int chunks = 2)
    {
        var points = Enumerable.Range(0, chunks).Select(i => new VectorPoint(
            ChunkPointId.For(versionId, i), new float[4] { 1, 0, 0, 0 },
            new ChunkPayload(_kbId, doc.Id, versionId, i, active, "text", null, null, null))).ToList();
        await _store.UpsertAsync(collection, points, CancellationToken.None);
    }

    private async Task SaveAsync() => await _h.Db.SaveChangesAsync(CancellationToken.None);

    /// <summary>A version run through Processing and then failed like the stale sweep does (next attempt = now).</summary>
    private async Task FailedByTheSweepAsync(Document doc, Guid versionId, int attempts)
    {
        for (var i = 1; i <= attempts; i++)
        {
            Doc(doc.Id).StartProcessing(versionId, _h.Clock.UtcNow);
            if (i < attempts)
            {
                Doc(doc.Id).FailProcessing(versionId, FailureReasonCodes.WorkerLost, _h.Clock.UtcNow);
            }
        }

        Doc(doc.Id).FailProcessing(versionId, FailureReasonCodes.WorkerLost, _h.Clock.UtcNow);
        await SaveAsync();
    }

    private async Task IndexedAsync(Document doc, Guid versionId)
    {
        Doc(doc.Id).StartProcessing(versionId, _h.Clock.UtcNow);
        Doc(doc.Id).MarkVersionIndexed(versionId, _index.Id, 2);
        await SaveAsync();
    }

    private async Task<long> CountAsync(Guid versionId, string? collection = null) =>
        await _store.CountByVersionAsync(collection ?? _index.Collection, versionId, CancellationToken.None);

    [Fact]
    public async Task Reconcile_VersionFailedTerminallyBySweep_DeletesItsActiveVectors()
    {
        await InitAsync();
        var doc = _h.AddDocument(_kbId, "Lost", DocumentVersionStatus.Uploaded);
        var versionId = doc.Versions.Single().Id;
        await WriteAsync(_index.Collection, doc, versionId, active: true); // the worker crashed after SetActive(true)
        await FailedByTheSweepAsync(doc, versionId, attempts: 3);

        var result = await Handler().HandleAsync(CancellationToken.None);

        Assert.Equal(0, await CountAsync(versionId));
        Assert.Equal(new ReconcileResult(1, 0), result);
        Assert.Equal(DocumentVersionStatus.Failed, Version(doc.Id, versionId).Status); // SQL untouched
    }

    [Fact]
    public async Task Reconcile_VersionWaitingForRetry_IsDeactivatedButKept()
    {
        await InitAsync();
        var doc = _h.AddDocument(_kbId, "Retry", DocumentVersionStatus.Uploaded);
        var versionId = doc.Versions.Single().Id;
        await WriteAsync(_index.Collection, doc, versionId, active: true);
        await FailedByTheSweepAsync(doc, versionId, attempts: 1);

        await Handler().HandleAsync(CancellationToken.None);

        Assert.Equal(2, await CountAsync(versionId));
        Assert.All(_store.Snapshot(_index.Collection), p => Assert.False(p.Payload.IsActive));
    }

    [Fact]
    public async Task Reconcile_VectorStoreDown_ChangesNoSqlState_AndTheNextPassFinishesTheJob()
    {
        await InitAsync();
        var doc = _h.AddDocument(_kbId, "Lost", DocumentVersionStatus.Uploaded);
        var versionId = doc.Versions.Single().Id;
        await WriteAsync(_index.Collection, doc, versionId, active: true);
        await FailedByTheSweepAsync(doc, versionId, attempts: 3);
        var attempts = Version(doc.Id, versionId).ProcessingAttempts;
        var saves = _h.Db.SaveCount;
        _store.FailWith = new DependencyUnavailableException(FailureReasonCodes.VectorStoreUnavailable);

        var down = await Handler().HandleAsync(CancellationToken.None);

        Assert.True(down.Failures > 0);
        Assert.Equal(0, down.VersionsCleaned);
        Assert.Equal(attempts, Version(doc.Id, versionId).ProcessingAttempts);
        Assert.Equal(saves, _h.Db.SaveCount);

        _store.FailWith = null;
        var up = await Handler().HandleAsync(CancellationToken.None);

        Assert.Equal(0, up.Failures);
        Assert.Equal(0, await CountAsync(versionId));
    }

    [Fact]
    public async Task Reconcile_SupersededIndexedVersion_LosesVectorsAndChunkRows_ButTheIndexedVersionIsUntouched()
    {
        await InitAsync();
        var doc = _h.AddDocument(_kbId, "Policy", DocumentVersionStatus.Uploaded, DocumentVersionStatus.Uploaded);
        var v1 = doc.Versions.First().Id;
        var v2 = doc.Versions.Last().Id;
        await IndexedAsync(doc, v1);
        await IndexedAsync(doc, v2);
        await WriteAsync(_index.Collection, doc, v1, active: true); // the delete after the switch failed once
        await WriteAsync(_index.Collection, doc, v2, active: true);
        _h.Db.Add(DocumentChunk.Create(_kbId, doc.Id, v1, _index.Id, 0, 3, null, null, "Secret heading", new string('a', 64)));

        await Handler().HandleAsync(CancellationToken.None);

        Assert.Equal(0, await CountAsync(v1));
        Assert.Empty(_h.Db.DocumentChunks.Where(c => c.VersionId == v1));
        Assert.Equal(2, await CountAsync(v2));
        Assert.All(_store.Snapshot(_index.Collection).Where(p => p.Payload.VersionId == v2), p => Assert.True(p.Payload.IsActive));
        Assert.Equal(v2, Doc(doc.Id).IndexedVersionId);
    }

    [Fact]
    public async Task Reconcile_VersionBeingProcessed_IsNeverTouched()
    {
        await InitAsync();
        var doc = _h.AddDocument(_kbId, "Busy", DocumentVersionStatus.Uploaded);
        var versionId = doc.Versions.Single().Id;
        Doc(doc.Id).StartProcessing(versionId, _h.Clock.UtcNow);
        await SaveAsync();
        await WriteAsync(_index.Collection, doc, versionId, active: false);

        await Handler().HandleAsync(CancellationToken.None);

        Assert.Equal(2, await CountAsync(versionId));
    }

    [Fact]
    public async Task Reconcile_SoftDeletedDocument_LosesVectorsAndChunkRowsInEveryNonRetiredCollection()
    {
        await InitAsync();
        var indexes = new IndexConfigurationService(_h.Db, _h.Query, _store, _ollama, _rag, _h.Clock, _h.Audit);
        _ollama.EmbeddingModel = "next-model";
        var building = await indexes.BeginRebuildAsync(CancellationToken.None);
        var doc = _h.AddDocument(_kbId, "Gone", DocumentVersionStatus.Uploaded);
        var versionId = doc.Versions.Single().Id;
        await WriteAsync(_index.Collection, doc, versionId, active: true);
        await WriteAsync(building.CollectionName, doc, versionId, active: true);
        _h.Db.Add(DocumentChunk.Create(_kbId, doc.Id, versionId, _index.Id, 0, 3, null, null, "Heading", new string('b', 64)));
        Doc(doc.Id).Delete(_h.Clock.UtcNow);
        await SaveAsync();

        await Handler().HandleAsync(CancellationToken.None);

        Assert.Equal(0, await CountAsync(versionId));
        Assert.Equal(0, await CountAsync(versionId, building.CollectionName));
        Assert.Empty(_h.Db.DocumentChunks.Where(c => c.DocumentId == doc.Id));
    }

    [Fact]
    public async Task Reconcile_IgnoresDocumentsWithNoActivityInsideTheWindow()
    {
        await InitAsync();
        var doc = _h.AddDocument(_kbId, "Old", DocumentVersionStatus.Uploaded);
        var versionId = doc.Versions.Single().Id;
        await FailedByTheSweepAsync(doc, versionId, attempts: 3);
        await WriteAsync(_index.Collection, doc, versionId, active: true);
        _h.Clock.Advance(TimeSpan.FromHours(_ingestion.OrphanWindowHours + 1));

        var result = await Handler().HandleAsync(CancellationToken.None);

        Assert.Equal(new ReconcileResult(0, 0), result);
        Assert.Equal(2, await CountAsync(versionId));
    }

    [Fact]
    public async Task Reconcile_RetriesTheCollectionDeleteOfARecentlyRetiredConfiguration()
    {
        await InitAsync();
        var retired = _h.Db.IndexConfigurations.Single();
        var old = IndexConfiguration.Create("old", 4, 700, 100, IndexConfigurationStatus.Building, _h.Clock.UtcNow);
        old.Retire();
        old.UpdatedAt = _h.Clock.UtcNow;
        _h.Db.Add(old);
        await _store.EnsureCollectionAsync(old.CollectionName, 4, CancellationToken.None); // the delete after retiring failed

        await Handler().HandleAsync(CancellationToken.None);

        Assert.Null(await _store.GetCollectionAsync(old.CollectionName, CancellationToken.None));
        Assert.NotNull(await _store.GetCollectionAsync(retired.CollectionName, CancellationToken.None)); // the active one stays
    }

    [Fact]
    public async Task Retire_WhenTheCollectionDeleteFails_LeavesTheCollectionFindable_AndReconcileDeletesItEvenAfterTheOrphanWindow()
    {
        await InitAsync();
        var faulty = new FaultInjectingVectorStore(_store);
        var indexes = new IndexConfigurationService(_h.Db, _h.Query, faulty, _ollama, _rag, _h.Clock, _h.Audit);
        _ollama.EmbeddingModel = "next-model";
        var building = await indexes.BeginRebuildAsync(CancellationToken.None);
        faulty.Before = (op, _) =>
        {
            if (op == nameof(IVectorStore.DeleteCollectionAsync))
            {
                throw new DependencyUnavailableException(FailureReasonCodes.VectorStoreUnavailable);
            }
        };

        await Assert.ThrowsAsync<DependencyUnavailableException>(() => indexes.RetireAsync(building.Id, CancellationToken.None));

        Assert.Equal(IndexConfigurationStatus.Retired, _h.Db.IndexConfigurations.Single(c => c.Id == building.Id).Status);
        Assert.NotNull(await _store.GetCollectionAsync(building.CollectionName, CancellationToken.None)); // text could still be in it
        _h.Clock.Advance(TimeSpan.FromHours(_ingestion.OrphanWindowHours * 3)); // long past the 72 h window

        await Handler().HandleAsync(CancellationToken.None);

        Assert.Null(await _store.GetCollectionAsync(building.CollectionName, CancellationToken.None));
        Assert.NotNull(await _store.GetCollectionAsync(_index.Collection, CancellationToken.None));
    }

    [Fact]
    public async Task Reconcile_RetiredCollectionDeleteFailing_IsRetriedOnTheNextPass_ForeverNotJustFor72Hours()
    {
        await InitAsync();
        var retired = IndexConfiguration.Create("old", 4, 700, 100, IndexConfigurationStatus.Building, _h.Clock.UtcNow);
        retired.Retire();
        _h.Db.Add(retired);
        await _store.EnsureCollectionAsync(retired.CollectionName, 4, CancellationToken.None);
        _h.Clock.Advance(TimeSpan.FromDays(40));
        var faulty = new FaultInjectingVectorStore(_store) { Before = (op, _) => { if (op == nameof(IVectorStore.DeleteCollectionAsync)) { throw new DependencyUnavailableException(FailureReasonCodes.VectorStoreUnavailable); } } };

        var down = await new ReconcileVectorsHandler(_h.Db, _h.Query, faulty, _ingestion, _h.Clock).HandleAsync(CancellationToken.None);
        Assert.Equal(1, down.Failures);
        Assert.NotNull(await _store.GetCollectionAsync(retired.CollectionName, CancellationToken.None));

        _h.Clock.Advance(TimeSpan.FromDays(40));
        await Handler().HandleAsync(CancellationToken.None);

        Assert.Null(await _store.GetCollectionAsync(retired.CollectionName, CancellationToken.None));
    }

    [Fact]
    public async Task Reconcile_NeverDeletesTheCollectionOfABuildingOrActiveConfiguration_OnlyRetiredOnes()
    {
        await InitAsync(); // Active
        var building = IndexConfiguration.Create("rebuilding-model", 4, 700, 100, IndexConfigurationStatus.Building, _h.Clock.UtcNow);
        var retired = IndexConfiguration.Create("retired-model", 4, 700, 100, IndexConfigurationStatus.Building, _h.Clock.UtcNow);
        retired.Retire();
        _h.Db.Add(building);
        _h.Db.Add(retired);
        foreach (var collection in new[] { building.CollectionName, retired.CollectionName })
        {
            await _store.EnsureCollectionAsync(collection, 4, CancellationToken.None);
        }

        _h.Clock.Advance(TimeSpan.FromDays(30)); // a rebuild that has been running for a long time is still a rebuild
        await Handler().HandleAsync(CancellationToken.None);

        Assert.NotNull(await _store.GetCollectionAsync(building.CollectionName, CancellationToken.None)); // mid-rebuild: its vectors are the work in progress
        Assert.NotNull(await _store.GetCollectionAsync(_index.Collection, CancellationToken.None));
        Assert.Null(await _store.GetCollectionAsync(retired.CollectionName, CancellationToken.None));
    }
}
