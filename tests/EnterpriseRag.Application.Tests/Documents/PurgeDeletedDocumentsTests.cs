using EnterpriseRag.Application.Documents;
using EnterpriseRag.Application.Tests.Fakes;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Domain.KnowledgeBases;

namespace EnterpriseRag.Application.Tests.Documents;

public class PurgeDeletedDocumentsTests
{
    private readonly TestHarness _h = new();

    private KnowledgeBase Kb()
    {
        var owner = _h.AddUser("owner@example.com", "Owner");
        return _h.AddKnowledgeBase("Docs", owner.Id);
    }

    [Fact]
    public async Task Purge_DeletesObjectsAndRows_OnlyAfterGrace_AndIsIdempotent()
    {
        var kb = Kb();
        var expired = _h.AddDocument(kb.Id, "Expired", DocumentVersionStatus.Uploaded, DocumentVersionStatus.Failed, DocumentVersionStatus.Uploaded);
        var recent = _h.AddDocument(kb.Id, "Recent", DocumentVersionStatus.Uploaded);
        var live = _h.AddDocument(kb.Id, "Live", DocumentVersionStatus.Uploaded);
        expired.Delete(_h.Clock.UtcNow);
        _h.Clock.Advance(TimeSpan.FromMinutes(_h.StorageOptions.PurgeGraceMinutes - 5));
        recent.Delete(_h.Clock.UtcNow);
        _h.Clock.Advance(TimeSpan.FromMinutes(10)); // expired: grace + 5 ago; recent: 10 minutes ago
        var expiredKeys = expired.Versions.Select(v => v.StorageKey).ToList();

        var result = await _h.PurgeDeletedDocuments().HandleAsync(CancellationToken.None);

        Assert.Equal(new PurgeResult(1, 3, 0), result);
        Assert.DoesNotContain(_h.Db.AllDocuments, d => d.Id == expired.Id);
        Assert.All(expiredKeys, k => Assert.False(_h.Storage.Objects.ContainsKey(k)));
        Assert.Contains(_h.Db.AllDocuments, d => d.Id == recent.Id);
        Assert.True(_h.Storage.Objects.ContainsKey(recent.Versions.Single().StorageKey));
        Assert.True(_h.Storage.Objects.ContainsKey(live.Versions.Single().StorageKey));
        Assert.Equal(AuditActions.DocumentPurged, Assert.Single(_h.Audit.Entries).Action);

        var again = await _h.PurgeDeletedDocuments().HandleAsync(CancellationToken.None);
        Assert.Equal(new PurgeResult(0, 0, 0), again);

        _h.Clock.Advance(TimeSpan.FromMinutes(_h.StorageOptions.PurgeGraceMinutes));
        var later = await _h.PurgeDeletedDocuments().HandleAsync(CancellationToken.None);
        Assert.Equal(new PurgeResult(1, 1, 0), later);
        Assert.Equal([live.Id], _h.Db.AllDocuments.Select(d => d.Id));
    }

    [Fact]
    public async Task Purge_ObjectAlreadyGone_IsIdempotent()
    {
        var kb = Kb();
        var doc = _h.AddDocument(kb.Id, "Gone", DocumentVersionStatus.Uploaded);
        doc.Delete(_h.Clock.UtcNow);
        _h.Storage.Objects.Clear(); // e.g. a previous run deleted the object but crashed before removing the row
        _h.Clock.Advance(TimeSpan.FromDays(1));

        var result = await _h.PurgeDeletedDocuments().HandleAsync(CancellationToken.None);

        Assert.Equal(new PurgeResult(1, 1, 0), result);
        Assert.Empty(_h.Db.AllDocuments);
    }

    [Theory]
    [InlineData(DocumentVersionStatus.Uploading)]
    [InlineData(DocumentVersionStatus.Pending)]
    public async Task Purge_AbandonedUploadingVersions_AreFailedThenPurged(DocumentVersionStatus abandonedStatus)
    {
        var kb = Kb();
        var doc = _h.AddDocument(kb.Id, "Doc", DocumentVersionStatus.Uploaded, abandonedStatus);
        var abandoned = doc.Versions.Single(v => v.VersionNumber == 2);
        _h.Storage.Objects[abandoned.StorageKey] = [1, 2, 3]; // the crashed request left a partial object behind
        var neverUploaded = _h.AddDocument(kb.Id, "NeverUploaded", abandonedStatus); // only version abandoned, no object
        _h.Clock.Advance(TimeSpan.FromMinutes(_h.StorageOptions.PurgeGraceMinutes + 1));
        var inFlight = _h.AddDocument(kb.Id, "InFlight", abandonedStatus); // still within the grace window

        var result = await _h.PurgeDeletedDocuments().HandleAsync(CancellationToken.None);

        var stored = _h.Db.AllDocuments.Single(d => d.Id == doc.Id);
        var version = stored.Versions.Single(v => v.VersionNumber == 2);
        Assert.Equal(DocumentVersionStatus.Failed, version.Status);
        Assert.Equal("abandoned", version.ErrorCode);
        Assert.False(_h.Storage.Objects.ContainsKey(abandoned.StorageKey));
        Assert.Equal(stored.Versions.Single(v => v.VersionNumber == 1).Id, stored.CurrentVersionId);
        Assert.True(_h.Storage.Objects.ContainsKey(stored.Versions.Single(v => v.VersionNumber == 1).StorageKey));
        Assert.Equal(DocumentVersionStatus.Failed, _h.Db.AllDocuments.Single(d => d.Id == neverUploaded.Id).Versions.Single().Status);
        Assert.Equal(abandonedStatus, _h.Db.AllDocuments.Single(d => d.Id == inFlight.Id).Versions.Single().Status);
        Assert.Equal(0, result.DocumentsPurged);
        Assert.Equal(2, result.ObjectsDeleted);
        Assert.Equal(0, result.Failures);

        // Once failed, the (now ordinary) version is purged with its document after a delete.
        stored.Delete(_h.Clock.UtcNow);
        _h.Clock.Advance(TimeSpan.FromDays(1));
        await _h.PurgeDeletedDocuments().HandleAsync(CancellationToken.None);
        Assert.DoesNotContain(_h.Db.AllDocuments, d => d.Id == doc.Id);
    }

    [Fact]
    public async Task Purge_ContinuesAfterSingleObjectFailure()
    {
        var kb = Kb();
        var failing = _h.AddDocument(kb.Id, "Failing", DocumentVersionStatus.Uploaded);
        var ok = _h.AddDocument(kb.Id, "Ok", DocumentVersionStatus.Uploaded, DocumentVersionStatus.Uploaded);
        failing.Delete(_h.Clock.UtcNow);
        ok.Delete(_h.Clock.UtcNow);
        _h.Clock.Advance(TimeSpan.FromDays(1));
        _h.Storage.DeleteFailure = new IOException("storage unavailable");
        _h.Storage.DeleteFailureKeys.Add(failing.Versions.Single().StorageKey);

        var result = await _h.PurgeDeletedDocuments().HandleAsync(CancellationToken.None);

        Assert.Equal(new PurgeResult(1, 2, 1), result);
        Assert.Equal([failing.Id], _h.Db.AllDocuments.Select(d => d.Id)); // kept for the next run
        Assert.True(_h.Storage.Objects.ContainsKey(failing.Versions.Single().StorageKey));

        _h.Storage.DeleteFailure = null;
        var retry = await _h.PurgeDeletedDocuments().HandleAsync(CancellationToken.None);
        Assert.Equal(new PurgeResult(1, 1, 0), retry);
        Assert.Empty(_h.Db.AllDocuments);
        Assert.Empty(_h.Storage.Objects);
    }

    [Fact]
    public void PurgeResult_DeconstructsInto_TheThreeOriginalCounts_OrAllFour()
    {
        var (documents, objects, failures) = new PurgeResult(1, 2, 3, 4);
        var (documentsAgain, objectsAgain, failuresAgain, conversations) = new PurgeResult(1, 2, 3, 4);

        Assert.Equal((1, 2, 3), (documents, objects, failures));
        Assert.Equal((1, 2, 3, 4), (documentsAgain, objectsAgain, failuresAgain, conversations));
    }

    [Fact]
    public async Task Purge_SaveConflict_CountsFailure_AndContinues()
    {
        var kb = Kb();
        var first = _h.AddDocument(kb.Id, "First", DocumentVersionStatus.Uploaded);
        var second = _h.AddDocument(kb.Id, "Second", DocumentVersionStatus.Uploaded);
        first.Delete(_h.Clock.UtcNow);
        second.Delete(_h.Clock.UtcNow);
        await _h.Db.SaveChangesAsync(CancellationToken.None); // commit the deletes
        _h.Clock.Advance(TimeSpan.FromDays(1));
        _h.Db.SaveFailures.Enqueue(new ConflictException("conflict"));

        var result = await _h.PurgeDeletedDocuments().HandleAsync(CancellationToken.None);

        Assert.Equal(1, result.DocumentsPurged);
        Assert.Equal(1, result.Failures);
        Assert.Single(_h.Db.AllDocuments);
    }

    [Fact]
    public async Task Purge_Cancelled_Throws()
    {
        var kb = Kb();
        _h.AddDocument(kb.Id, "Doc", DocumentVersionStatus.Uploaded).Delete(_h.Clock.UtcNow);
        _h.Clock.Advance(TimeSpan.FromDays(1));
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        _h.Storage.DeleteFailure = new OperationCanceledException(cts.Token);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _h.PurgeDeletedDocuments().HandleAsync(cts.Token));
    }
}
