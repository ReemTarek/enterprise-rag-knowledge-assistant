using System.Security.Cryptography;
using System.Text;
using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Documents;
using EnterpriseRag.Application.Indexing;
using EnterpriseRag.Application.Rag;
using EnterpriseRag.Application.Tests.Fakes;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Domain.Indexing;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Application.Tests.Indexing;

public sealed class IndexDocumentVersionTests
{
    private readonly TestHarness _h = new();
    private readonly InMemoryVectorStore _store = new();
    private readonly FaultInjectingVectorStore _vectors;
    private readonly FakeEmbeddingService _embeddings = new(dimensions: 16);
    private readonly FakeDocumentProcessor _processor = new();
    private readonly OllamaOptions _ollama = new() { EmbeddingModel = "fake-embedding", EmbeddingDimensions = 16 };
    private readonly RagOptions _rag = new() { ChunkSize = 20, ChunkOverlap = 4 };
    private readonly IngestionOptions _ingestion = new() { BatchSize = 2, RetryBackoffSeconds = 30, MaxAttempts = 3 };
    private readonly Guid _kbId = Guid.NewGuid();
    private bool _noActiveIndex;

    public IndexDocumentVersionTests()
    {
        _vectors = new FaultInjectingVectorStore(_store);
        _processor.Result = Paragraphs(6);
    }

    private static ExtractedDocument Paragraphs(int count, string prefix = "Paragraph") =>
        new([new ExtractedSection(
            string.Join("\n\n", Enumerable.Range(0, count).Select(i => $"{prefix} {i} has some words to fill the chunk nicely.")), null, null)]);

    private IndexConfigurationService Indexes() => new(_h.Db, _h.Query, _vectors, _ollama, _rag, _h.Clock, _h.Audit);

    private IndexDocumentVersionHandler Handler() =>
        new(_h.Db, _h.Query, Indexes(), _processor, _embeddings, _vectors, _h.Storage, _rag, _ingestion, _h.Clock, _h.Audit);

    private Document Doc(Guid id) => _h.Db.AllDocuments.Single(d => d.Id == id);

    private static DocumentVersion Version(Document doc, Guid versionId) => doc.Versions.Single(v => v.Id == versionId);

    /// <summary>What the queue does: Uploaded to Processing, attempt counted and saved before any parsing.</summary>
    private async Task<IngestionJob> ClaimAsync(Document doc, DocumentVersion version)
    {
        if (!_noActiveIndex)
        {
            await Indexes().EnsureActiveAsync(CancellationToken.None); // the Worker loop does this at start
        }

        var fresh = Doc(doc.Id);
        fresh.StartProcessing(version.Id, _h.Clock.UtcNow);
        await _h.Db.SaveChangesAsync(CancellationToken.None);
        return new IngestionJob(_kbId, doc.Id, version.Id, Version(Doc(doc.Id), version.Id).ProcessingAttempts);
    }

    private async Task<(Document Doc, IngestionJob Job)> UploadedAndClaimedAsync(string title = "Handbook")
    {
        var doc = _h.AddDocument(_kbId, title, DocumentVersionStatus.Uploaded);
        var job = await ClaimAsync(doc, doc.Versions.Single());
        return (Doc(doc.Id), job);
    }

    private DocumentVersion AddUploadedVersion(Document doc)
    {
        var fresh = Doc(doc.Id);
        var versionId = Guid.CreateVersion7();
        var key = StorageKeys.For(_kbId, doc.Id, versionId);
        var v = fresh.AddVersion("v.pdf", DetectedFileType.Pdf, key, _h.Clock.UtcNow);
        v.Id = versionId;
        var bytes = Encoding.UTF8.GetBytes("%PDF-" + versionId);
        _h.Storage.Objects[key] = bytes;
        fresh.MarkVersionUploading(versionId);
        fresh.MarkVersionUploaded(versionId, Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.Length);
        _h.Db.SaveChangesAsync(CancellationToken.None).GetAwaiter().GetResult();
        return Version(Doc(doc.Id), versionId);
    }

    private string Collection() => _h.Db.IndexConfigurations.Single(c => c.Status == IndexConfigurationStatus.Active).CollectionName;

    [Fact]
    public async Task Index_ValidDocument_UpsertsChunksWithDeterministicIds_MarksIndexed_AndActivates()
    {
        var (doc, job) = await UploadedAndClaimedAsync();

        var outcome = await Handler().HandleAsync(job, CancellationToken.None);

        Assert.Equal(IndexOutcomeKind.Indexed, outcome.Kind);
        var points = _store.Snapshot(Collection());
        Assert.Equal(6, points.Count);
        Assert.Equal(6, outcome.ChunkCount);
        for (var i = 0; i < points.Count; i++)
        {
            Assert.Equal(ChunkPointId.For(job.VersionId, i), points[i].Id);
            Assert.Equal(i, points[i].Payload.ChunkIndex);
            Assert.Equal((_kbId, doc.Id, job.VersionId), (points[i].Payload.KnowledgeBaseId, points[i].Payload.DocumentId, points[i].Payload.VersionId));
            Assert.True(points[i].Payload.IsActive);
            Assert.Contains($"Paragraph {i} ", points[i].Payload.Text);
            Assert.Equal(16, points[i].Vector.Length);
        }

        var after = Doc(doc.Id);
        var version = Version(after, job.VersionId);
        Assert.Equal(DocumentVersionStatus.Indexed, version.Status);
        Assert.Equal(6, version.ChunkCount);
        Assert.Equal(job.VersionId, after.IndexedVersionId);
        var config = _h.Db.IndexConfigurations.Single();
        Assert.Equal(config.Id, version.IndexConfigurationId);

        var chunks = _h.Db.DocumentChunks.Where(c => c.VersionId == job.VersionId).OrderBy(c => c.ChunkIndex).ToList();
        Assert.Equal(6, chunks.Count);
        Assert.All(chunks, c => Assert.Equal(config.Id, c.IndexConfigurationId));
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(points[2].Payload.Text))), chunks[2].TextSha256);
        Assert.All(_embeddings.Purposes, p => Assert.Equal(EmbeddingPurpose.Document, p));
    }

    [Fact]
    public async Task Index_UsesTheStoredCollectionName_OfTheActiveConfiguration()
    {
        var (_, job) = await UploadedAndClaimedAsync();
        await Handler().HandleAsync(job, CancellationToken.None);

        var config = _h.Db.IndexConfigurations.Single();
        Assert.NotEmpty(_store.Snapshot(config.CollectionName));
        Assert.Equal(1, _h.Db.IndexConfigurations.Count());
    }

    [Fact]
    public async Task Index_RetryAfterCrashBetweenUpsertAndMarkIndexed_LeavesSamePointCount()
    {
        using var crash = new CancellationTokenSource();
        var (doc, job) = await UploadedAndClaimedAsync();
        // The process "dies" (shutdown cancellation) right after the vectors were written, before the version is marked Indexed.
        _vectors.Before = (op, _) =>
        {
            if (op == nameof(IVectorStore.SetActiveAsync))
            {
                crash.Cancel();
                throw new OperationCanceledException(crash.Token);
            }
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Handler().HandleAsync(job, crash.Token));
        Assert.Equal(DocumentVersionStatus.Processing, Version(Doc(doc.Id), job.VersionId).Status);
        var written = _store.Snapshot(Collection()).Count;
        Assert.Equal(6, written);

        _vectors.Before = null;
        var outcome = await Handler().HandleAsync(job, CancellationToken.None); // the stale sweep + claim would hand the same version out again

        Assert.Equal(IndexOutcomeKind.Indexed, outcome.Kind);
        Assert.Equal(6, await _store.CountByVersionAsync(Collection(), job.VersionId, CancellationToken.None));
        Assert.Equal(6, _h.Db.DocumentChunks.Count(c => c.VersionId == job.VersionId));
        Assert.All(_store.Snapshot(Collection()), p => Assert.True(p.Payload.IsActive));
    }

    [Fact]
    public async Task Index_ShorterContentOnRetry_RemovesStaleHigherChunkIndexes()
    {
        using var crash = new CancellationTokenSource();
        var (doc, job) = await UploadedAndClaimedAsync();
        _vectors.Before = (op, _) =>
        {
            if (op == nameof(IVectorStore.SetActiveAsync))
            {
                crash.Cancel(); // the process dies after writing the long version's 6 chunks
                throw new OperationCanceledException(crash.Token);
            }
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Handler().HandleAsync(job, crash.Token));
        Assert.Equal(6, await _store.CountByVersionAsync(Collection(), job.VersionId, CancellationToken.None));

        _vectors.Before = null;
        _processor.Result = Paragraphs(3); // the retry sees shorter content
        var outcome = await Handler().HandleAsync(job, CancellationToken.None);

        Assert.Equal(3, outcome.ChunkCount);
        var points = _store.Snapshot(Collection());
        Assert.Equal([0, 1, 2], points.Select(p => p.Payload.ChunkIndex));
        Assert.Equal(3, _h.Db.DocumentChunks.Count(c => c.VersionId == job.VersionId));
        Assert.Equal(3, Version(Doc(doc.Id), job.VersionId).ChunkCount);
    }

    [Fact]
    public async Task Index_NoText_FailsWithNoText_AndIsNotRetried()
    {
        var (doc, job) = await UploadedAndClaimedAsync();
        _processor.FailWith = new DocumentProcessingException(FailureReasonCodes.NoText);

        var outcome = await Handler().HandleAsync(job, CancellationToken.None);

        Assert.Equal(new IndexOutcome(IndexOutcomeKind.Failed, FailureReasonCodes.NoText), outcome);
        var version = Version(Doc(doc.Id), job.VersionId);
        Assert.Equal(DocumentVersionStatus.Failed, version.Status);
        Assert.Equal(FailureReasonCodes.NoText, version.ErrorCode);
        Assert.Null(version.NextAttemptAt);
        Assert.Equal(0, _embeddings.CallCount);
        Assert.Contains(_h.Audit.Entries, e => e.Action == AuditActions.DocumentIndexFailed && e.DetailsJson!.Contains("no_text"));
    }

    [Fact]
    public async Task Index_EmbeddingUnavailable_FailsTransient_SetsNextAttempt_WritesNoVectors()
    {
        var (doc, job) = await UploadedAndClaimedAsync();
        _embeddings.FailWith = new DependencyUnavailableException(FailureReasonCodes.EmbeddingUnavailable);

        var outcome = await Handler().HandleAsync(job, CancellationToken.None);

        Assert.Equal(FailureReasonCodes.EmbeddingUnavailable, outcome.Code);
        var version = Version(Doc(doc.Id), job.VersionId);
        Assert.Equal(DocumentVersionStatus.Failed, version.Status);
        Assert.Equal(_h.Clock.UtcNow.AddSeconds(30), version.NextAttemptAt); // 30 s * 2^(attempt - 1)
        Assert.Empty(_store.Snapshot(Collection()));
        Assert.Empty(_h.Db.DocumentChunks.Where(c => c.VersionId == job.VersionId));
    }

    [Fact]
    public async Task Index_BackoffDoublesPerAttempt_AndNoNextAttemptOnceAttemptsAreExhausted()
    {
        var (doc, job) = await UploadedAndClaimedAsync();
        _embeddings.FailWith = new DependencyUnavailableException(FailureReasonCodes.EmbeddingUnavailable);
        await Handler().HandleAsync(job, CancellationToken.None);

        var second = await ClaimAsync(doc, Version(Doc(doc.Id), job.VersionId));
        Assert.Equal(2, second.Attempt);
        await Handler().HandleAsync(second, CancellationToken.None);
        Assert.Equal(_h.Clock.UtcNow.AddSeconds(60), Version(Doc(doc.Id), job.VersionId).NextAttemptAt);

        var third = await ClaimAsync(doc, Version(Doc(doc.Id), job.VersionId));
        await Handler().HandleAsync(third, CancellationToken.None);
        Assert.Null(Version(Doc(doc.Id), job.VersionId).NextAttemptAt); // MaxAttempts (3) reached: final
        Assert.Equal(FailureReasonCodes.EmbeddingUnavailable, Version(Doc(doc.Id), job.VersionId).ErrorCode);
    }

    [Fact]
    public async Task Index_PartialUpsertFailure_LeavesNoActivePoints()
    {
        var (doc, job) = await UploadedAndClaimedAsync();
        _vectors.Before = (op, n) =>
        {
            if (op == nameof(IVectorStore.UpsertAsync) && n == 2)
            {
                throw new DependencyUnavailableException(FailureReasonCodes.VectorStoreUnavailable);
            }
        };

        var outcome = await Handler().HandleAsync(job, CancellationToken.None);

        Assert.Equal(FailureReasonCodes.VectorStoreUnavailable, outcome.Code);
        var points = _store.Snapshot(Collection());
        Assert.NotEmpty(points); // the first batch was written
        Assert.All(points, p => Assert.False(p.Payload.IsActive));
        var hits = await _store.SearchAsync(Collection(), _embeddings.Embed("paragraph words"), new VectorSearchFilter([_kbId], OnlyActive: true), 10, -1f, CancellationToken.None);
        Assert.Empty(hits);
        var version = Version(Doc(doc.Id), job.VersionId);
        Assert.Equal(DocumentVersionStatus.Failed, version.Status);
        Assert.NotNull(version.NextAttemptAt);
        Assert.Null(Doc(doc.Id).IndexedVersionId);
    }

    [Fact]
    public async Task Index_PermanentFailure_RemovesTheVectorsItWrote()
    {
        var (_, job) = await UploadedAndClaimedAsync();
        _ingestion.MaxAttempts = 1;
        _vectors.Before = (op, n) =>
        {
            if (op == nameof(IVectorStore.UpsertAsync) && n == 2)
            {
                throw new DependencyUnavailableException(FailureReasonCodes.VectorStoreUnavailable);
            }
        };

        await Handler().HandleAsync(job, CancellationToken.None);

        Assert.Empty(_store.Snapshot(Collection()));
    }

    [Fact]
    public async Task Index_SupersededVersion_DoesNotMovePointer_AndDeletesItsVectors()
    {
        var doc = _h.AddDocument(_kbId, "Policy", DocumentVersionStatus.Uploaded);
        var v1 = doc.Versions.Single();
        var v2 = AddUploadedVersion(doc);
        var job1 = await ClaimAsync(doc, v1);
        var job2 = await ClaimAsync(doc, v2);

        // The newer version is indexed first; the older one finishes later.
        Assert.Equal(IndexOutcomeKind.Indexed, (await Handler().HandleAsync(job2, CancellationToken.None)).Kind);
        var late = await Handler().HandleAsync(job1, CancellationToken.None);

        Assert.Equal(IndexOutcomeKind.Skipped, late.Kind);
        var after = Doc(doc.Id);
        Assert.Equal(v2.Id, after.IndexedVersionId);
        Assert.Equal(0, await _store.CountByVersionAsync(Collection(), v1.Id, CancellationToken.None));
        Assert.Equal(6, await _store.CountByVersionAsync(Collection(), v2.Id, CancellationToken.None));
        Assert.All(_store.Snapshot(Collection()), p => Assert.True(p.Payload.IsActive));
        Assert.Empty(_h.Db.DocumentChunks.Where(c => c.VersionId == v1.Id));
        Assert.Equal(6, _h.Db.DocumentChunks.Count(c => c.VersionId == v2.Id));
    }

    [Fact]
    public async Task Index_NewVersion_RetiresThePreviousIndexedVersion_AndEveryOlderOne()
    {
        var doc = _h.AddDocument(_kbId, "Policy", DocumentVersionStatus.Uploaded);
        var v1 = doc.Versions.Single();
        var job1 = await ClaimAsync(doc, v1);
        await Handler().HandleAsync(job1, CancellationToken.None);
        var v2 = AddUploadedVersion(doc);
        var v3 = AddUploadedVersion(doc);

        // v2 failed halfway earlier (inactive leftovers), then v3 is indexed: v1 (previous) and v2 (older leftovers) lose their vectors.
        var job2 = await ClaimAsync(doc, v2);
        _processor.Result = Paragraphs(3);
        _vectors.Before = (op, n) =>
        {
            if (op == nameof(IVectorStore.UpsertAsync) && n == 2)
            {
                throw new DependencyUnavailableException(FailureReasonCodes.VectorStoreUnavailable);
            }
        };
        await Handler().HandleAsync(job2, CancellationToken.None);
        _vectors.Before = null;
        Assert.True(await _store.CountByVersionAsync(Collection(), v2.Id, CancellationToken.None) > 0);

        var job3 = await ClaimAsync(doc, v3);
        await Handler().HandleAsync(job3, CancellationToken.None);

        Assert.Equal(v3.Id, Doc(doc.Id).IndexedVersionId);
        Assert.Equal(0, await _store.CountByVersionAsync(Collection(), v1.Id, CancellationToken.None));
        Assert.Equal(0, await _store.CountByVersionAsync(Collection(), v2.Id, CancellationToken.None));
        Assert.Equal(3, await _store.CountByVersionAsync(Collection(), v3.Id, CancellationToken.None));
        Assert.Empty(_h.Db.DocumentChunks.Where(c => c.VersionId == v1.Id));
    }

    [Fact]
    public async Task Index_DoesNotTouchTheVectorsOfANewerVersionThatIsStillProcessing()
    {
        var doc = _h.AddDocument(_kbId, "Policy", DocumentVersionStatus.Uploaded);
        var v1 = doc.Versions.Single();
        var v2 = AddUploadedVersion(doc);
        var job1 = await ClaimAsync(doc, v1);
        await ClaimAsync(doc, v2); // v2 is being processed by another worker and has already written inactive points
        await Indexes().EnsureActiveAsync(CancellationToken.None);
        var inFlight = new VectorPoint(ChunkPointId.For(v2.Id, 0), new float[16], new ChunkPayload(_kbId, doc.Id, v2.Id, 0, false, "x", null, null, null));
        await _store.UpsertAsync(Collection(), [inFlight], CancellationToken.None);

        await Handler().HandleAsync(job1, CancellationToken.None); // v1 becomes the indexed version

        Assert.Equal(v1.Id, Doc(doc.Id).IndexedVersionId);
        Assert.Equal(1, await _store.CountByVersionAsync(Collection(), v2.Id, CancellationToken.None));
        Assert.Equal(6, await _store.CountByVersionAsync(Collection(), v1.Id, CancellationToken.None));
    }

    [Fact]
    public async Task Index_DocumentDeletedWhileProcessing_RemovesWrittenVectors_AndLeavesStatus()
    {
        var (doc, job) = await UploadedAndClaimedAsync();
        var deleted = false;
        _vectors.Before = (op, n) =>
        {
            if (op == nameof(IVectorStore.UpsertAsync) && n == 2 && !deleted)
            {
                deleted = true;
                var d = Doc(doc.Id);
                d.Delete(_h.Clock.UtcNow);
                _h.Db.SaveChangesAsync(CancellationToken.None).GetAwaiter().GetResult();
            }
        };

        var outcome = await Handler().HandleAsync(job, CancellationToken.None);

        Assert.Equal(IndexOutcomeKind.Skipped, outcome.Kind);
        Assert.Empty(_store.Snapshot(Collection()));
        Assert.Empty(_h.Db.DocumentChunks.Where(c => c.VersionId == job.VersionId));
        var after = Doc(doc.Id);
        Assert.True(after.IsDeleted);
        Assert.Equal(DocumentVersionStatus.Deleting, Version(after, job.VersionId).Status);
        Assert.Null(after.IndexedVersionId);
        Assert.DoesNotContain(_h.Audit.Entries, e => e.Action == AuditActions.DocumentIndexed);
    }

    [Fact]
    public async Task Index_VersionAlreadyDeleting_DoesNothing()
    {
        var (doc, job) = await UploadedAndClaimedAsync();
        Doc(doc.Id).Delete(_h.Clock.UtcNow);
        await _h.Db.SaveChangesAsync(CancellationToken.None);

        var outcome = await Handler().HandleAsync(job, CancellationToken.None);

        Assert.Equal(IndexOutcomeKind.Skipped, outcome.Kind);
        Assert.Equal(0, _processor.CallCount);
        Assert.Equal(0, _embeddings.CallCount);
    }

    [Fact]
    public async Task Index_UnknownDocument_IsSkipped()
    {
        var outcome = await Handler().HandleAsync(new IngestionJob(_kbId, Guid.NewGuid(), Guid.NewGuid(), 1), CancellationToken.None);
        Assert.Equal(IndexOutcomeKind.Skipped, outcome.Kind);
    }

    [Fact]
    public async Task Index_FileMissingInStorage_FailsExtractionFailed()
    {
        var (doc, job) = await UploadedAndClaimedAsync();
        _h.Storage.Objects.Clear();

        var outcome = await Handler().HandleAsync(job, CancellationToken.None);

        Assert.Equal(FailureReasonCodes.ExtractionFailed, outcome.Code);
        var version = Version(Doc(doc.Id), job.VersionId);
        Assert.Equal(DocumentVersionStatus.Failed, version.Status);
        Assert.Null(version.NextAttemptAt);
        Assert.Equal(0, _processor.CallCount);
    }

    [Fact]
    public async Task Index_Audit_HasIdsAndCountsOnly()
    {
        const string secret = "TOP-SECRET-PAYLOAD-TEXT";
        _processor.Result = new ExtractedDocument([new ExtractedSection(secret + " and more words around it.", 1, "Secret Heading")]);
        var (_, job) = await UploadedAndClaimedAsync();

        await Handler().HandleAsync(job, CancellationToken.None);

        var entry = Assert.Single(_h.Audit.Entries, e => e.Action == AuditActions.DocumentIndexed);
        Assert.Equal(job.DocumentId.ToString(), entry.TargetId);
        Assert.Contains(job.VersionId.ToString(), entry.DetailsJson);
        Assert.Contains("\"Chunks\":1", entry.DetailsJson);
        Assert.DoesNotContain("SECRET", entry.DetailsJson, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Heading", entry.DetailsJson, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Index_FailureAudit_NeverEchoesExceptionMessages()
    {
        const string secret = "TOP-SECRET-PAYLOAD-TEXT";
        var (_, job) = await UploadedAndClaimedAsync();
        _processor.FailWith = new InvalidOperationException("boom with " + secret);

        var outcome = await Handler().HandleAsync(job, CancellationToken.None);

        Assert.Equal(FailureReasonCodes.Unexpected, outcome.Code);
        Assert.All(_h.Audit.Entries, e => Assert.DoesNotContain("SECRET", e.DetailsJson ?? "", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Index_WhenTheConfiguredModelChanged_FailsWithTransientIndexMismatch_AndEmbedsNothing()
    {
        var (doc, job) = await UploadedAndClaimedAsync();
        await Indexes().EnsureActiveAsync(CancellationToken.None);
        _ollama.EmbeddingModel = "another-model";

        var outcome = await Handler().HandleAsync(job, CancellationToken.None);

        Assert.Equal(FailureReasonCodes.IndexMismatch, outcome.Code);
        Assert.Equal(0, _embeddings.CallCount);
        Assert.Equal(0, _processor.CallCount);
        Assert.NotNull(Version(Doc(doc.Id), job.VersionId).NextAttemptAt);
    }

    [Fact]
    public async Task Index_WithoutAnActiveIndex_FailsWithIndexMismatch_BecauseOnlyTheWorkerLoopCreatesIt()
    {
        _noActiveIndex = true;
        var (_, job) = await UploadedAndClaimedAsync();
        var outcome = await Handler().HandleAsync(job, CancellationToken.None);
        Assert.Equal(FailureReasonCodes.IndexMismatch, outcome.Code);
    }

    [Theory]
    [InlineData("embedding_count_mismatch", FailureReasonCodes.EmbeddingUnavailable)]
    [InlineData("embedding_dimension_mismatch", FailureReasonCodes.IndexMismatch)]
    [InlineData("vector_collection_missing", FailureReasonCodes.IndexMismatch)]
    [InlineData("vector_collection_mismatch", FailureReasonCodes.IndexMismatch)]
    [InlineData("vector_store_response_invalid", FailureReasonCodes.VectorStoreUnavailable)]
    [InlineData("vector_store_rejected", FailureReasonCodes.Unexpected)]
    [InlineData("anything else with TOP-SECRET", FailureReasonCodes.Unexpected)]
    public async Task Index_InvalidOperationFromAdapters_MapsToASafeReasonCode(string message, string expected)
    {
        var (doc, job) = await UploadedAndClaimedAsync();
        _processor.Result = Paragraphs(2);
        var thrower = message.StartsWith("embedding_", StringComparison.Ordinal) ? "embedding" : message.StartsWith("anything", StringComparison.Ordinal) ? "processor" : "vectors";
        if (thrower == "embedding")
        {
            _embeddings.FailWith = new InvalidOperationException(message);
        }
        else if (thrower == "processor")
        {
            _processor.FailWith = new InvalidOperationException(message);
        }
        else
        {
            _vectors.Before = (op, _) =>
            {
                if (op == nameof(IVectorStore.UpsertAsync))
                {
                    throw new InvalidOperationException(message);
                }
            };
        }

        var outcome = await Handler().HandleAsync(job, CancellationToken.None);

        Assert.Equal(expected, outcome.Code);
        Assert.Equal(expected, Version(Doc(doc.Id), job.VersionId).ErrorCode);
        Assert.Equal(FailureReasonCodes.IsTransient(expected), Version(Doc(doc.Id), job.VersionId).NextAttemptAt is not null);
    }

    [Fact]
    public async Task Index_Cancellation_LeavesProcessing_ForTheStaleSweep()
    {
        var (doc, job) = await UploadedAndClaimedAsync();
        using var cts = new CancellationTokenSource();
        _embeddings.FailWith = new OperationCanceledException(cts.Token);
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Handler().HandleAsync(job, cts.Token));

        Assert.Equal(DocumentVersionStatus.Processing, Version(Doc(doc.Id), job.VersionId).Status);
    }

    [Fact]
    public async Task Index_ZeroChunks_FailsWithNoText()
    {
        var (_, job) = await UploadedAndClaimedAsync();
        _processor.Result = new ExtractedDocument([new ExtractedSection("  \n\n ", null, null)]);

        var outcome = await Handler().HandleAsync(job, CancellationToken.None);

        Assert.Equal(FailureReasonCodes.NoText, outcome.Code);
    }

    [Fact]
    public async Task Index_ArabicPdfWithLostDots_IsIndexedWithAWarning()
    {
        var degraded = string.Concat(Enumerable.Repeat("تحدد سياسة الاجازات السنوية حقوق الموظفين وواجباتهم في المؤسسة. ", 8)).Replace('ب', 'ٮ').Replace('ن', 'ں');
        // Healthy text has dotted letters; this one lost them to dotless forms.
        degraded = degraded.Replace('ي', 'ى').Replace('ت', 'ٮ').Replace('ث', 'ٮ');
        _processor.Result = new ExtractedDocument([new ExtractedSection(degraded, 1, null)]);
        var (doc, job) = await UploadedAndClaimedAsync();

        var outcome = await Handler().HandleAsync(job, CancellationToken.None);

        Assert.Equal(IndexOutcomeKind.Indexed, outcome.Kind);
        Assert.Equal(ArabicTextQuality.LowQualityWarning, Version(Doc(doc.Id), job.VersionId).WarningCode);
        Assert.Equal(_processor.LastType, DetectedFileType.Pdf);
    }

    [Fact]
    public async Task Index_ProofOfLife_MovesTheProcessingStartForward_BetweenBatches()
    {
        var (doc, job) = await UploadedAndClaimedAsync();
        var started = Version(Doc(doc.Id), job.VersionId).ProcessingStartedAt;
        _vectors.Before = (op, _) =>
        {
            if (op == nameof(IVectorStore.UpsertAsync))
            {
                _h.Clock.Advance(TimeSpan.FromMinutes(10));
            }
        };

        await Handler().HandleAsync(job, CancellationToken.None);

        Assert.True(Version(Doc(doc.Id), job.VersionId).ProcessingStartedAt > started!.Value.AddMinutes(10));
    }

    [Fact]
    public async Task Index_StaleRunAfterTheSweepAndAReclaim_IsSkipped_AndWritesNothing()
    {
        var (doc, oldJob) = await UploadedAndClaimedAsync();
        // The old run stalled; the stale sweep failed it as worker_lost and a new claim (attempt 2) owns the version now.
        Doc(doc.Id).FailProcessing(oldJob.VersionId, FailureReasonCodes.WorkerLost, _h.Clock.UtcNow);
        await _h.Db.SaveChangesAsync(CancellationToken.None);
        var newJob = await ClaimAsync(doc, Version(Doc(doc.Id), oldJob.VersionId));
        Assert.Equal(2, newJob.Attempt);
        var savesBefore = _h.Db.SaveCount;

        var outcome = await Handler().HandleAsync(oldJob, CancellationToken.None); // the old run wakes up

        Assert.Equal(IndexOutcomeKind.Skipped, outcome.Kind);
        Assert.Equal(0, _processor.CallCount);
        Assert.Equal(0, _embeddings.CallCount);
        Assert.Equal(0, _vectors.Calls(nameof(IVectorStore.UpsertAsync)));
        Assert.Empty(_vectors.ActiveLog);
        Assert.Equal(savesBefore, _h.Db.SaveCount);
        var version = Version(Doc(doc.Id), oldJob.VersionId);
        Assert.Equal(DocumentVersionStatus.Processing, version.Status);
        Assert.Equal(2, version.ProcessingAttempts);
        Assert.Empty(_h.Db.DocumentChunks.Where(c => c.VersionId == oldJob.VersionId));
    }

    [Fact]
    public async Task Index_SupersededVersion_NeverActivatesItsVectors()
    {
        var doc = _h.AddDocument(_kbId, "Policy", DocumentVersionStatus.Uploaded);
        var v1 = doc.Versions.Single();
        var v2 = AddUploadedVersion(doc);
        var job1 = await ClaimAsync(doc, v1);
        var job2 = await ClaimAsync(doc, v2);
        await Handler().HandleAsync(job2, CancellationToken.None);
        _vectors.ActiveLog.Clear();

        await Handler().HandleAsync(job1, CancellationToken.None); // the older version finishes after the newer one

        Assert.DoesNotContain(_vectors.ActiveLog, e => e.VersionId == v1.Id && e.IsActive);
        Assert.Equal(v2.Id, Doc(doc.Id).IndexedVersionId);
    }

    [Fact]
    public async Task Index_TimeoutException_IsRetryable_WithTheTimeoutCode()
    {
        var (doc, job) = await UploadedAndClaimedAsync();
        _processor.FailWith = new TimeoutException("db or extraction took too long TOP-SECRET");

        var outcome = await Handler().HandleAsync(job, CancellationToken.None);

        Assert.Equal(FailureReasonCodes.Timeout, outcome.Code);
        Assert.NotNull(Version(Doc(doc.Id), job.VersionId).NextAttemptAt);
    }

    [Fact]
    public async Task Index_TransientDatabaseFailureAtTheFinalSave_StaysRetryable_AndLeavesNoActivePoints()
    {
        var (doc, job) = await UploadedAndClaimedAsync();
        _vectors.Before = (op, _) =>
        {
            if (op == nameof(IVectorStore.SetActiveAsync))
            {
                _h.Db.SaveFailures.Enqueue(new DependencyUnavailableException(FailureReasonCodes.DatabaseUnavailable)); // the next save (the final one) fails
            }
        };

        var outcome = await Handler().HandleAsync(job, CancellationToken.None);

        Assert.Equal(new IndexOutcome(IndexOutcomeKind.Failed, FailureReasonCodes.DatabaseUnavailable), outcome);
        var version = Version(Doc(doc.Id), job.VersionId);
        Assert.Equal(DocumentVersionStatus.Failed, version.Status);
        Assert.Equal(FailureReasonCodes.DatabaseUnavailable, version.ErrorCode);
        Assert.NotNull(version.NextAttemptAt);
        Assert.Null(Doc(doc.Id).IndexedVersionId);
        Assert.All(_store.Snapshot(Collection()), p => Assert.False(p.Payload.IsActive)); // activated before the save: switched off again
    }

    [Fact]
    public async Task Index_TransientDatabaseFailures_AreBoundedByMaxAttempts()
    {
        var (doc, job) = await UploadedAndClaimedAsync();
        _processor.FailWith = new DependencyUnavailableException(FailureReasonCodes.DatabaseUnavailable);
        var current = job;
        for (var attempt = 1; attempt <= _ingestion.MaxAttempts; attempt++)
        {
            await Handler().HandleAsync(current, CancellationToken.None);
            var v = Version(Doc(doc.Id), job.VersionId);
            Assert.Equal(attempt < _ingestion.MaxAttempts, v.NextAttemptAt is not null);
            if (attempt < _ingestion.MaxAttempts)
            {
                current = await ClaimAsync(doc, v);
            }
        }

        var last = Version(Doc(doc.Id), job.VersionId);
        Assert.Equal(DocumentVersionStatus.Failed, last.Status);
        Assert.Equal(FailureReasonCodes.DatabaseUnavailable, last.ErrorCode);
        Assert.Null(last.NextAttemptAt);
    }
}
