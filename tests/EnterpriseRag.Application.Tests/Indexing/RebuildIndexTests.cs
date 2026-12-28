using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Indexing;
using EnterpriseRag.Application.Rag;
using EnterpriseRag.Application.Tests.Fakes;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Domain.Indexing;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Application.Tests.Indexing;

/// <summary>Model-change / lost-collection rebuild: re-embed every indexed version into a Building collection, validate, switch, retire.</summary>
public sealed class RebuildIndexTests
{
    private readonly TestHarness _h = new();
    private readonly InMemoryVectorStore _store = new();
    private readonly FaultInjectingVectorStore _vectors;
    private readonly FakeDocumentProcessor _processor = new();
    private readonly OllamaOptions _ollama = new() { EmbeddingModel = "model-a", EmbeddingDimensions = 16 };
    private readonly RagOptions _rag = new() { ChunkSize = 20, ChunkOverlap = 4 };
    private readonly IngestionOptions _ingestion = new() { BatchSize = 2, MaxAttempts = 3 };
    private readonly Guid _kbId;
    private FakeEmbeddingService _embeddings = new(16, "model-a");

    public RebuildIndexTests()
    {
        _vectors = new FaultInjectingVectorStore(_store);
        _kbId = _h.AddKnowledgeBase("Docs", _h.AddUser("owner@example.com").Id).Id;
        _processor.Result = new([new ExtractedSection(
            string.Join("\n\n", Enumerable.Range(0, 4).Select(i => $"Paragraph {i} has some words to fill the chunk nicely.")), null, null)]);
    }

    private IndexConfigurationService Indexes() => new(_h.Db, _h.Query, _vectors, _ollama, _rag, _h.Clock, _h.Audit);

    private IndexDocumentVersionHandler Indexer() =>
        new(_h.Db, _h.Query, Indexes(), _processor, _embeddings, _vectors, _h.Storage, _rag, _ingestion, _h.Clock, _h.Audit);

    private RebuildIndexHandler Rebuild() => new(_h.Db, _h.Query, Indexes(), Indexer(), _vectors, _ollama, _h.Audit);

    private Document Doc(Guid id) => _h.Db.AllDocuments.Single(d => d.Id == id);

    private IndexConfiguration Active() => _h.Db.IndexConfigurations.Single(c => c.Status == IndexConfigurationStatus.Active);

    /// <summary>A document indexed under the current (model-a) configuration through the real handler.</summary>
    private async Task<Document> IndexedDocAsync(string title)
    {
        var doc = _h.AddDocument(_kbId, title, DocumentVersionStatus.Uploaded);
        var version = doc.Versions.Single();
        await Indexes().EnsureActiveAsync(CancellationToken.None);
        Doc(doc.Id).StartProcessing(version.Id, _h.Clock.UtcNow);
        await _h.Db.SaveChangesAsync(CancellationToken.None);
        var outcome = await Indexer().HandleAsync(new IngestionJob(_kbId, doc.Id, version.Id, 1), CancellationToken.None);
        Assert.Equal(IndexOutcomeKind.Indexed, outcome.Kind);
        return Doc(doc.Id);
    }

    private void SwitchToModelB()
    {
        _ollama.EmbeddingModel = "model-b";
        _ollama.EmbeddingDimensions = 8;
        _embeddings = new FakeEmbeddingService(8, "model-b");
    }

    [Fact]
    public async Task Rebuild_ReembedsIndexedVersionsIntoBuildingCollection_ThenActivates()
    {
        var doc = await IndexedDocAsync("Handbook");
        var versionId = doc.Versions.Single().Id;
        var old = Active();
        var chunks = _store.Snapshot(old.CollectionName).Count;
        Assert.True(chunks > 0);
        SwitchToModelB();

        var activated = await Rebuild().HandleAsync(CancellationToken.None);

        Assert.True(activated);
        var fresh = Active();
        Assert.NotEqual(old.Id, fresh.Id);
        Assert.Equal(("model-b", 8), (fresh.EmbeddingModel, fresh.Dimensions));
        Assert.Equal(IndexConfigurationStatus.Retired, _h.Db.IndexConfigurations.Single(c => c.Id == old.Id).Status);
        Assert.Null(await _store.GetCollectionAsync(old.CollectionName, CancellationToken.None)); // the old collection is gone
        var points = _store.Snapshot(fresh.CollectionName);
        Assert.Equal(chunks, points.Count);
        Assert.All(points, p => { Assert.True(p.Payload.IsActive); Assert.Equal(8, p.Vector.Length); Assert.Equal(versionId, p.Payload.VersionId); });
        Assert.Equal(chunks, _h.Db.DocumentChunks.Count(c => c.VersionId == versionId && c.IndexConfigurationId == fresh.Id));
        Assert.Empty(_h.Db.DocumentChunks.Where(c => c.IndexConfigurationId == old.Id));
        var version = Doc(doc.Id).Versions.Single();
        Assert.Equal(fresh.Id, version.IndexConfigurationId);
        Assert.Equal((DocumentVersionStatus.Indexed, versionId), (version.Status, Doc(doc.Id).IndexedVersionId));
        Assert.Contains(_h.Audit.Entries, e => e.Action == "index.activated");
    }

    [Fact]
    public async Task Rebuild_WhenActiveCollectionMissing_IsTriggered()
    {
        var doc = await IndexedDocAsync("Handbook");
        var old = Active();
        var chunks = _store.Snapshot(old.CollectionName).Count;
        await _store.DeleteCollectionAsync(old.CollectionName, CancellationToken.None); // Qdrant volume reset

        var activated = await Rebuild().HandleAsync(CancellationToken.None);

        Assert.True(activated);
        var fresh = Active();
        Assert.NotEqual(old.CollectionName, fresh.CollectionName);
        Assert.Equal(chunks, _store.Snapshot(fresh.CollectionName).Count);
        Assert.Equal("model-a", fresh.EmbeddingModel);
        Assert.Equal(doc.Versions.Single().Id, Doc(doc.Id).IndexedVersionId);
    }

    [Fact]
    public async Task Rebuild_MissingCollectionWithNothingIndexed_IsLeftToEnsureActive()
    {
        await Indexes().EnsureActiveAsync(CancellationToken.None);
        await _store.DeleteCollectionAsync(Active().CollectionName, CancellationToken.None);

        Assert.False(await Rebuild().HandleAsync(CancellationToken.None));
        Assert.DoesNotContain(_h.Db.IndexConfigurations, c => c.Status == IndexConfigurationStatus.Building);
    }

    [Fact]
    public async Task Rebuild_ValidationMismatch_DoesNotActivate()
    {
        var doc = await IndexedDocAsync("Handbook");
        var old = Active();
        SwitchToModelB();
        _vectors.Before = (op, _) =>
        {
            if (op == nameof(IVectorStore.CountByVersionAsync))
            {
                var building = _h.Db.IndexConfigurations.Single(c => c.Status == IndexConfigurationStatus.Building).CollectionName;
                if (_store.Snapshot(building).Count > 0)
                {
                    _store.DeleteByVersionAsync(building, doc.Versions.Single().Id, CancellationToken.None).GetAwaiter().GetResult(); // a point went missing
                }
            }
        };

        var activated = await Rebuild().HandleAsync(CancellationToken.None);

        Assert.False(activated);
        Assert.Equal(old.Id, Active().Id);
        Assert.Single(_h.Db.IndexConfigurations, c => c.Status == IndexConfigurationStatus.Building);
        Assert.NotNull(await _store.GetCollectionAsync(old.CollectionName, CancellationToken.None)); // nothing retired
        Assert.Equal(old.Id, Doc(doc.Id).Versions.Single().IndexConfigurationId);
    }

    [Fact]
    public async Task Rebuild_DuringBuild_QueriesAndIngestsAreRefusedAsIndexMismatch()
    {
        await IndexedDocAsync("Handbook");
        SwitchToModelB();
        await Indexes().BeginRebuildAsync(CancellationToken.None); // Building exists, Active is still model-a

        var ex = await Assert.ThrowsAsync<IndexMismatchException>(() => Indexes().GetActiveAsync(CancellationToken.None));

        Assert.Equal(IndexMismatchException.EmbeddingModelChanged, ex.Reason);
    }

    [Fact]
    public async Task Rebuild_NothingChanged_DoesNothing()
    {
        await IndexedDocAsync("Handbook");
        var before = _h.Db.IndexConfigurations.Count();
        _vectors.Log.Clear();

        Assert.False(await Rebuild().HandleAsync(CancellationToken.None));

        Assert.Equal(before, _h.Db.IndexConfigurations.Count());
        Assert.DoesNotContain(nameof(IVectorStore.UpsertAsync), _vectors.Log);
    }

    [Fact]
    public async Task Rebuild_InterruptedBuild_ResumesWithoutReembeddingFinishedVersions()
    {
        await IndexedDocAsync("First");
        await IndexedDocAsync("Second");
        SwitchToModelB();
        var calls = 0;
        _vectors.Before = (op, _) =>
        {
            if (op == nameof(IVectorStore.UpsertAsync) && ++calls == 3) // first version done (2 batches of 2 chunks), the second fails
            {
                throw new DependencyUnavailableException(FailureReasonCodes.VectorStoreUnavailable);
            }
        };

        Assert.False(await Rebuild().HandleAsync(CancellationToken.None));
        Assert.Equal(IndexConfigurationStatus.Active, _h.Db.IndexConfigurations.Single(c => c.EmbeddingModel == "model-a").Status);

        _vectors.Before = null;
        var embeddedBefore = _embeddings.TextCount;
        Assert.True(await Rebuild().HandleAsync(CancellationToken.None));

        Assert.Equal(embeddedBefore + 4, _embeddings.TextCount); // only the unfinished version's chunks were embedded again
        Assert.Equal(IndexConfigurationStatus.Retired, _h.Db.IndexConfigurations.Single(c => c.EmbeddingModel == "model-a").Status);
        Assert.Equal(8, _store.Snapshot(Active().CollectionName).Count);
    }

    [Fact]
    public async Task Rebuild_SkipsDeletedDocuments()
    {
        var kept = await IndexedDocAsync("Kept");
        var deleted = await IndexedDocAsync("Deleted");
        Doc(deleted.Id).Delete(_h.Clock.UtcNow);
        await _h.Db.SaveChangesAsync(CancellationToken.None);
        SwitchToModelB();

        Assert.True(await Rebuild().HandleAsync(CancellationToken.None));

        Assert.All(_store.Snapshot(Active().CollectionName), p => Assert.Equal(kept.Id, p.Payload.DocumentId));
    }

    [Fact]
    public async Task Rebuild_VanishedSourceFile_IsSkippedAndFlagged_WhileTheOtherDocumentsAreRebuiltAndActivated()
    {
        var first = await IndexedDocAsync("First");
        var gone = await IndexedDocAsync("Gone");
        var last = await IndexedDocAsync("Last");
        var goneVersion = gone.Versions.Single();
        _h.Storage.Objects.Remove(goneVersion.StorageKey); // the file of one document vanished from object storage
        var old = Active();
        SwitchToModelB();
        var handler = Rebuild();

        var activated = await handler.HandleAsync(CancellationToken.None);

        Assert.True(activated);
        Assert.False(handler.Pending);
        Assert.Null(handler.LastFailureCode);
        Assert.Equal(1, handler.SkippedSources);
        var fresh = Active();
        Assert.NotEqual(old.Id, fresh.Id);
        var points = _store.Snapshot(fresh.CollectionName);
        Assert.Equal(new[] { first.Id, last.Id }.Order().ToArray(), points.Select(p => p.Payload.DocumentId).Distinct().Order().ToArray());
        Assert.DoesNotContain(points, p => p.Payload.DocumentId == gone.Id); // nothing of the vanished document is answerable from the new collection
        // SQL: the vanished version is Failed with a stable terminal code, it is not Indexed any more and owns no chunk rows of the new index.
        var flagged = Doc(gone.Id).Versions.Single();
        Assert.Equal(DocumentVersionStatus.Failed, flagged.Status);
        Assert.Equal(FailureReasonCodes.ExtractionFailed, flagged.ErrorCode);
        Assert.Null(flagged.NextAttemptAt);
        Assert.False(FailureReasonCodes.IsTransient(flagged.ErrorCode!)); // the claim loop never offers it again
        Assert.Empty(_h.Db.DocumentChunks.Where(c => c.VersionId == goneVersion.Id && c.IndexConfigurationId == fresh.Id));
        // The versions that were rebuilt are validated and moved to the new configuration.
        foreach (var doc in new[] { first, last })
        {
            var version = Doc(doc.Id).Versions.Single();
            Assert.Equal((DocumentVersionStatus.Indexed, fresh.Id), (version.Status, version.IndexConfigurationId));
            Assert.Equal(version.ChunkCount, _store.Snapshot(fresh.CollectionName).Count(p => p.Payload.VersionId == version.Id));
        }

        // Audit: ids and the code only.
        var entry = Assert.Single(_h.Audit.Entries, e => e.Action == "index.rebuild_source_skipped");
        Assert.Equal(gone.Id.ToString(), entry.TargetId);
        Assert.Contains(goneVersion.Id.ToString(), entry.DetailsJson);
        Assert.Contains(FailureReasonCodes.ExtractionFailed, entry.DetailsJson);
        Assert.DoesNotContain("Gone", entry.DetailsJson!);
    }

    [Fact]
    public async Task Rebuild_AfterASkippedSource_NextRebuildIgnoresTheFailedVersion_AndStillActivates()
    {
        await IndexedDocAsync("First");
        var gone = await IndexedDocAsync("Gone");
        _h.Storage.Objects.Remove(gone.Versions.Single().StorageKey);
        SwitchToModelB();
        Assert.True(await Rebuild().HandleAsync(CancellationToken.None));
        _ollama.EmbeddingModel = "model-c";
        _embeddings = new FakeEmbeddingService(8, "model-c");

        var again = Rebuild();
        Assert.True(await again.HandleAsync(CancellationToken.None));

        Assert.Equal(0, again.SkippedSources); // already flagged: not Indexed, so not a source
        Assert.Equal("model-c", Active().EmbeddingModel);
    }

    [Fact]
    public async Task Rebuild_ATerminalExtractionFailure_IsSkippedToo_NotJustAMissingFile()
    {
        await IndexedDocAsync("First");
        var broken = await IndexedDocAsync("Broken");
        SwitchToModelB();
        var calls = 0;
        _processor.DuringExtraction = () =>
        {
            if (++calls == 2)
            {
                _processor.FailWith = new DocumentProcessingException(FailureReasonCodes.NoText);
            }
            else
            {
                _processor.FailWith = null;
            }
        };

        var handler = Rebuild();
        Assert.True(await handler.HandleAsync(CancellationToken.None));

        Assert.Equal(1, handler.SkippedSources);
        var version = Doc(broken.Id).Versions.Single();
        Assert.Equal((DocumentVersionStatus.Failed, FailureReasonCodes.NoText), (version.Status, version.ErrorCode));
    }

    [Fact]
    public async Task Rebuild_TransientFailureOnASource_DoesNotActivate_AndKeepsEverythingIndexed()
    {
        var doc = await IndexedDocAsync("Handbook");
        var old = Active();
        SwitchToModelB();
        _embeddings.FailWith = new DependencyUnavailableException(FailureReasonCodes.EmbeddingUnavailable);
        var handler = Rebuild();

        var activated = await handler.HandleAsync(CancellationToken.None);

        Assert.False(activated);
        Assert.True(handler.Pending); // the loop keeps claiming nothing and retries
        Assert.Equal(FailureReasonCodes.EmbeddingUnavailable, handler.LastFailureCode);
        Assert.Equal(old.Id, Active().Id);
        Assert.Equal(DocumentVersionStatus.Indexed, Doc(doc.Id).Versions.Single().Status); // a transient failure never flags a document
        Assert.DoesNotContain(_h.Audit.Entries, e => e.Action == "index.rebuild_source_skipped");
    }

    [Fact]
    public async Task Rebuild_SameModelNameWithDifferentDimensions_IsARebuild()
    {
        var doc = await IndexedDocAsync("Handbook");
        var old = Active();
        _ollama.EmbeddingDimensions = 8; // the model name did not change, only the dimensions (a different variant of the model)
        _embeddings = new FakeEmbeddingService(8, "model-a");

        var activated = await Rebuild().HandleAsync(CancellationToken.None);

        Assert.True(activated);
        var fresh = Active();
        Assert.NotEqual(old.Id, fresh.Id);
        Assert.NotEqual(old.CollectionName, fresh.CollectionName);
        Assert.Equal(("model-a", 8), (fresh.EmbeddingModel, fresh.Dimensions));
        Assert.All(_store.Snapshot(fresh.CollectionName), p => Assert.Equal(8, p.Vector.Length));
        Assert.Equal(IndexConfigurationStatus.Retired, _h.Db.IndexConfigurations.Single(c => c.Id == old.Id).Status);
        Assert.Null(await _store.GetCollectionAsync(old.CollectionName, CancellationToken.None));
        Assert.Equal(fresh.Id, Doc(doc.Id).Versions.Single().IndexConfigurationId);
    }

    [Fact]
    public async Task Rebuild_StaleBuildingOfAnotherModel_IsRetiredAndRestarted()
    {
        await IndexedDocAsync("Handbook");
        SwitchToModelB();
        var stale = await Indexes().BeginRebuildAsync(CancellationToken.None);
        _ollama.EmbeddingModel = "model-c"; // the owner changed the model again before the build finished
        _embeddings = new FakeEmbeddingService(8, "model-c");

        Assert.True(await Rebuild().HandleAsync(CancellationToken.None));

        Assert.Equal("model-c", Active().EmbeddingModel);
        Assert.Equal(IndexConfigurationStatus.Retired, _h.Db.IndexConfigurations.Single(c => c.Id == stale.Id).Status);
        Assert.Null(await _store.GetCollectionAsync(stale.CollectionName, CancellationToken.None));
    }

    [Fact]
    public async Task Rebuild_MoreVectorsThanChunkRows_FailsValidation_AndDoesNotActivate()
    {
        var doc = await IndexedDocAsync("Handbook");
        var old = Active();
        SwitchToModelB();
        var extra = false;
        _vectors.Before = (op, _) =>
        {
            if (op == nameof(IVectorStore.CountByVersionAsync) && !extra)
            {
                var building = _h.Db.IndexConfigurations.Single(c => c.Status == IndexConfigurationStatus.Building).CollectionName;
                if (_store.Snapshot(building).Count > 0)
                {
                    extra = true; // a stray point of the same version that has no chunk row
                    var versionId = doc.Versions.Single().Id;
                    _store.UpsertAsync(building,
                        [new VectorPoint(ChunkPointId.For(versionId, 999), new float[8], new ChunkPayload(_kbId, doc.Id, versionId, 999, true, "x", null, null, null))],
                        CancellationToken.None).GetAwaiter().GetResult();
                }
            }
        };

        var handler = Rebuild();
        var activated = await handler.HandleAsync(CancellationToken.None);

        Assert.True(extra);
        Assert.False(activated);
        Assert.Equal(old.Id, Active().Id);
        Assert.Equal("rebuild_validation_failed", handler.LastFailureCode);
    }

    [Fact]
    public async Task Rebuild_DocumentDeletedWhileThePassRuns_DoesNotBlockActivation_AndItsVectorsDoNotCarryOver()
    {
        // ReindexAsync returns 0 only for a version that is no longer the indexed version of a LIVE document: here a document
        // deleted by the API while the Worker is mid-pass. That is not a failure (nothing may be answered from it anyway).
        await IndexedDocAsync("First");
        _h.Clock.Advance(TimeSpan.FromMinutes(1));
        await IndexedDocAsync("Second");
        var survivor = Guid.Empty;
        var upsertsBefore = _vectors.Calls(nameof(IVectorStore.UpsertAsync));
        SwitchToModelB();
        _vectors.Before = (op, count) =>
        {
            if (op == nameof(IVectorStore.UpsertAsync) && count == upsertsBefore + 1)
            {
                var order = _h.Db.AllDocuments.OrderBy(d => d.CreatedAt).ThenBy(d => d.Id).Select(d => d.Id).ToList(); // the rebuild order
                survivor = order[0]; // being embedded right now
                Doc(order[1]).Delete(_h.Clock.UtcNow); // deleted by the API before the rebuild reaches it
                _h.Db.SaveChangesAsync(CancellationToken.None).GetAwaiter().GetResult();
            }
        };

        var activated = await Rebuild().HandleAsync(CancellationToken.None);

        Assert.True(activated);
        Assert.All(_store.Snapshot(Active().CollectionName), p => Assert.Equal(survivor, p.Payload.DocumentId));
        Assert.NotEmpty(_store.Snapshot(Active().CollectionName));
    }
}
