using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Documents;
using EnterpriseRag.Application.Indexing;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Domain.Identity;
using EnterpriseRag.Domain.KnowledgeBases;
using EnterpriseRag.Infrastructure.Ingestion;
using EnterpriseRag.Infrastructure.Persistence;
using EnterpriseRag.Infrastructure.Tests.Persistence;
using EnterpriseRag.Shared.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseRag.Infrastructure.Tests.Ingestion;

[Collection(SqlServerCollection.Name)]
public sealed class SqlIngestionQueueTests(SqlServerFixture fixture)
{
    private static readonly DateTime Now = new(2026, 12, 28, 10, 0, 0, DateTimeKind.Utc);
    private readonly Guid _ownerId = Guid.CreateVersion7();
    private readonly IngestionOptions _options = new() { MaxAttempts = 3, RetryBackoffSeconds = 30, ClaimTimeoutMinutes = 15 };

    private async Task<ServiceProvider> MigratedAsync()
    {
        var sp = InfrastructureHarness.Build(fixture.NewDatabaseConnectionString(), new FakeDateTimeProvider(Now), currentUserId: _ownerId.ToString());
        await InfrastructureHarness.MigrateAsync(sp);
        return sp;
    }

    private SqlIngestionQueue Queue(AsyncServiceScope scope) => new(scope.ServiceProvider.GetRequiredService<AppDbContext>(), _options);

    private sealed record Seeded(Guid KnowledgeBaseId, Guid DocumentId, Guid VersionId);

    private async Task<KnowledgeBase> AddKnowledgeBaseAsync(ServiceProvider sp)
    {
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var owner = User.Create($"owner-{Guid.NewGuid():N}@example.com", "Owner", "hash", GlobalRole.User, mustChangePassword: false);
        owner.Id = _ownerId;
        if (!await db.Users.AnyAsync(u => u.Id == _ownerId))
        {
            db.Add(owner);
        }

        var kb = KnowledgeBase.Create("Docs " + Guid.NewGuid().ToString("N"), null, _ownerId);
        db.Add(kb);
        await db.SaveChangesAsync();
        return kb;
    }

    /// <summary>One document with one version moved to <paramref name="status"/> through the real domain methods.</summary>
    private async Task<Seeded> AddVersionAsync(
        ServiceProvider sp, Guid kbId, DocumentVersionStatus status, DateTime createdAt, Action<Document, Guid>? customize = null, bool withHash = true)
    {
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var doc = Document.Create(kbId, "Doc " + Guid.NewGuid().ToString("N")[..8], _ownerId);
        var versionId = Guid.CreateVersion7();
        var version = doc.AddVersion("file.pdf", DetectedFileType.Pdf, StorageKeys.For(kbId, doc.Id, versionId), createdAt);
        version.Id = versionId;
        doc.MarkVersionUploading(versionId);
        if (status == DocumentVersionStatus.Pending)
        {
            db.Add(doc);
            await db.SaveChangesAsync();
            return new Seeded(kbId, doc.Id, versionId);
        }

        if (withHash)
        {
            doc.MarkVersionUploaded(versionId, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Guid.NewGuid().ToByteArray())), 10);
        }
        else
        {
            doc.MarkVersionFailed(versionId, "corrupt");
        }

        customize?.Invoke(doc, versionId);
        db.Add(doc);
        await db.SaveChangesAsync();
        return new Seeded(kbId, doc.Id, versionId);
    }

    /// <summary>The audit interceptor stamps CreatedAt with the clock on insert; tests that need an order set it afterwards.</summary>
    private static async Task SetCreatedAtAsync(ServiceProvider sp, Guid versionId, DateTime createdAt)
    {
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.DocumentVersions.Where(v => v.Id == versionId).ExecuteUpdateAsync(s => s.SetProperty(v => v.CreatedAt, createdAt));
    }

    private static async Task<DocumentVersion> ReadAsync(ServiceProvider sp, Guid versionId)
    {
        await using var scope = sp.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().DocumentVersions.AsNoTracking().SingleAsync(v => v.Id == versionId);
    }

    [Fact]
    public async Task Claim_PicksOldestUploaded_AndSetsProcessing()
    {
        await using var sp = await MigratedAsync();
        var kb = await AddKnowledgeBaseAsync(sp);
        var newer = await AddVersionAsync(sp, kb.Id, DocumentVersionStatus.Uploaded, Now);
        var oldest = await AddVersionAsync(sp, kb.Id, DocumentVersionStatus.Uploaded, Now);
        var middle = await AddVersionAsync(sp, kb.Id, DocumentVersionStatus.Uploaded, Now);
        await SetCreatedAtAsync(sp, newer.VersionId, Now.AddMinutes(-1));
        await SetCreatedAtAsync(sp, middle.VersionId, Now.AddMinutes(-5));
        await SetCreatedAtAsync(sp, oldest.VersionId, Now.AddMinutes(-10));

        await using var scope = sp.CreateAsyncScope();
        var job = await Queue(scope).ClaimNextAsync(Now, CancellationToken.None);

        Assert.Equal(new IngestionJob(kb.Id, oldest.DocumentId, oldest.VersionId, 1), job);
        var stored = await ReadAsync(sp, oldest.VersionId);
        Assert.Equal(DocumentVersionStatus.Processing, stored.Status);
        Assert.Equal(1, stored.ProcessingAttempts);
        Assert.Equal(Now, stored.ProcessingStartedAt);
        Assert.Equal(DocumentVersionStatus.Uploaded, (await ReadAsync(sp, middle.VersionId)).Status);
        Assert.Equal(DocumentVersionStatus.Uploaded, (await ReadAsync(sp, newer.VersionId)).Status);
    }

    [Fact]
    public async Task Claim_WhenNothingIsEligible_ReturnsNull()
    {
        await using var sp = await MigratedAsync();
        var kb = await AddKnowledgeBaseAsync(sp);
        await AddVersionAsync(sp, kb.Id, DocumentVersionStatus.Pending, Now);
        await using var scope = sp.CreateAsyncScope();
        Assert.Null(await Queue(scope).ClaimNextAsync(Now, CancellationToken.None));
    }

    [Fact]
    public async Task Claim_PersistsTheAttemptBeforeReturning_SoItIsVisibleToOtherConnections()
    {
        await using var sp = await MigratedAsync();
        var kb = await AddKnowledgeBaseAsync(sp);
        var seeded = await AddVersionAsync(sp, kb.Id, DocumentVersionStatus.Uploaded, Now);

        await using (var scope = sp.CreateAsyncScope())
        {
            Assert.NotNull(await Queue(scope).ClaimNextAsync(Now, CancellationToken.None));
        }

        // A brand-new context (the Worker "crashed" right after the claim): the attempt is already counted.
        var stored = await ReadAsync(sp, seeded.VersionId);
        Assert.Equal((DocumentVersionStatus.Processing, 1), (stored.Status, stored.ProcessingAttempts));
    }

    [Fact]
    public async Task Claim_EightConcurrentClaimersOverThreeVersions_YieldThreeDistinctJobs()
    {
        await using var sp = await MigratedAsync();
        var kb = await AddKnowledgeBaseAsync(sp);
        var seeded = new List<Seeded>();
        for (var i = 0; i < 3; i++)
        {
            seeded.Add(await AddVersionAsync(sp, kb.Id, DocumentVersionStatus.Uploaded, Now.AddMinutes(-10 + i)));
        }

        var gate = new TaskCompletionSource();
        var claimers = Enumerable.Range(0, 8).Select(_ => Task.Run(async () =>
        {
            await gate.Task;
            await using var scope = sp.CreateAsyncScope();
            return await Queue(scope).ClaimNextAsync(Now, CancellationToken.None);
        })).ToList();
        gate.SetResult();
        var jobs = (await Task.WhenAll(claimers)).Where(j => j is not null).Select(j => j!).ToList();

        Assert.Equal(3, jobs.Count);
        Assert.Equal(3, jobs.Select(j => j.VersionId).Distinct().Count());
        Assert.Equal(seeded.Select(s => s.VersionId).Order(), jobs.Select(j => j.VersionId).Order());
        foreach (var s in seeded)
        {
            var stored = await ReadAsync(sp, s.VersionId);
            Assert.Equal((DocumentVersionStatus.Processing, 1), (stored.Status, stored.ProcessingAttempts));
        }
    }

    [Fact]
    public async Task Claim_SkipsDeletedDocumentsAndDeletedKnowledgeBases()
    {
        await using var sp = await MigratedAsync();
        var liveKb = await AddKnowledgeBaseAsync(sp);
        var deadKb = await AddKnowledgeBaseAsync(sp);
        var deletedDoc = await AddVersionAsync(sp, liveKb.Id, DocumentVersionStatus.Uploaded, Now.AddMinutes(-30), (d, _) => d.Delete(Now));
        var inDeadKb = await AddVersionAsync(sp, deadKb.Id, DocumentVersionStatus.Uploaded, Now.AddMinutes(-20));
        var live = await AddVersionAsync(sp, liveKb.Id, DocumentVersionStatus.Uploaded, Now.AddMinutes(-10));
        await using (var scope = sp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var kb = await db.KnowledgeBases.SingleAsync(k => k.Id == deadKb.Id);
            kb.MarkDeleted(Now);
            await db.SaveChangesAsync();
        }

        await using var claimScope = sp.CreateAsyncScope();
        var queue = Queue(claimScope);
        var job = await queue.ClaimNextAsync(Now, CancellationToken.None);
        Assert.Equal(live.VersionId, job!.VersionId);
        Assert.Null(await queue.ClaimNextAsync(Now, CancellationToken.None));
        Assert.Equal(DocumentVersionStatus.Deleting, (await ReadAsync(sp, deletedDoc.VersionId)).Status);
        Assert.Equal(DocumentVersionStatus.Uploaded, (await ReadAsync(sp, inDeadKb.VersionId)).Status);
    }

    private static void FailTransient(Document doc, Guid versionId, int attempts, DateTime nextAttempt, string code = "embedding_unavailable")
    {
        for (var i = 0; i < attempts; i++)
        {
            doc.StartProcessing(versionId, Now.AddHours(-1));
            doc.FailProcessing(versionId, code, i == attempts - 1 ? nextAttempt : Now.AddHours(-1));
        }
    }

    [Fact]
    public async Task Claim_RetriesTransientFailed_OnlyAfterNextAttemptAt_AndBelowMaxAttempts()
    {
        await using var sp = await MigratedAsync();
        var kb = await AddKnowledgeBaseAsync(sp);
        var due = await AddVersionAsync(sp, kb.Id, DocumentVersionStatus.Failed, Now.AddMinutes(-9), (d, v) => FailTransient(d, v, 1, Now.AddSeconds(30)));

        await using (var early = sp.CreateAsyncScope())
        {
            Assert.Null(await Queue(early).ClaimNextAsync(Now, CancellationToken.None)); // backoff not over
        }

        await using (var later = sp.CreateAsyncScope())
        {
            var job = await Queue(later).ClaimNextAsync(Now.AddSeconds(31), CancellationToken.None);
            Assert.Equal((due.VersionId, 2), (job!.VersionId, job.Attempt));
        }

        Assert.Equal(2, (await ReadAsync(sp, due.VersionId)).ProcessingAttempts);
    }

    [Fact]
    public async Task Claim_NeverOffersAPoisonVersion_OnceMaxAttemptsAreUsed()
    {
        await using var sp = await MigratedAsync();
        var kb = await AddKnowledgeBaseAsync(sp);
        var exhausted = await AddVersionAsync(sp, kb.Id, DocumentVersionStatus.Failed, Now.AddMinutes(-9), (d, v) => FailTransient(d, v, 3, Now.AddSeconds(-1)));
        var permanent = await AddVersionAsync(sp, kb.Id, DocumentVersionStatus.Failed, Now.AddMinutes(-8), (d, v) => FailTransient(d, v, 1, Now.AddSeconds(-1), code: "no_text"));
        var noRetryTime = await AddVersionAsync(sp, kb.Id, DocumentVersionStatus.Failed, Now.AddMinutes(-7),
            (d, v) => { d.StartProcessing(v, Now.AddHours(-1)); d.FailProcessing(v, "embedding_unavailable", null); });

        await using var scope = sp.CreateAsyncScope();
        Assert.Null(await Queue(scope).ClaimNextAsync(Now.AddDays(1), CancellationToken.None));
        Assert.Equal(3, (await ReadAsync(sp, exhausted.VersionId)).ProcessingAttempts);
        _ = (permanent, noRetryTime);
    }

    [Fact]
    public async Task Claim_IgnoresFailedUploads_WithoutSha256()
    {
        await using var sp = await MigratedAsync();
        var kb = await AddKnowledgeBaseAsync(sp);
        await AddVersionAsync(sp, kb.Id, DocumentVersionStatus.Failed, Now.AddMinutes(-5), withHash: false);

        await using var scope = sp.CreateAsyncScope();
        Assert.Null(await Queue(scope).ClaimNextAsync(Now.AddDays(1), CancellationToken.None));
    }

    [Fact]
    public async Task RequeueStale_FailsOldProcessingWithWorkerLost_KeepsFreshOnes()
    {
        await using var sp = await MigratedAsync();
        var kb = await AddKnowledgeBaseAsync(sp);
        var stale = await AddVersionAsync(sp, kb.Id, DocumentVersionStatus.Uploaded, Now.AddHours(-2), (d, v) => d.StartProcessing(v, Now.AddMinutes(-20)));
        var fresh = await AddVersionAsync(sp, kb.Id, DocumentVersionStatus.Uploaded, Now.AddHours(-2), (d, v) => d.StartProcessing(v, Now.AddMinutes(-5)));

        await using var scope = sp.CreateAsyncScope();
        var count = await Queue(scope).RequeueStaleAsync(Now, TimeSpan.FromMinutes(15), CancellationToken.None);

        Assert.Equal(1, count);
        var failed = await ReadAsync(sp, stale.VersionId);
        Assert.Equal((DocumentVersionStatus.Failed, FailureReasonCodes.WorkerLost, Now), (failed.Status, failed.ErrorCode, failed.NextAttemptAt));
        Assert.Equal(DocumentVersionStatus.Processing, (await ReadAsync(sp, fresh.VersionId)).Status);

        // And the stale one is claimable again at once.
        await using var claimScope = sp.CreateAsyncScope();
        var job = await Queue(claimScope).ClaimNextAsync(Now, CancellationToken.None);
        Assert.Equal((stale.VersionId, 2), (job!.VersionId, job.Attempt));
    }

    [Fact]
    public async Task PoisonDocument_ThatKeepsKillingTheWorker_EndsFailedAfterMaxAttempts()
    {
        await using var sp = await MigratedAsync();
        var kb = await AddKnowledgeBaseAsync(sp);
        var poison = await AddVersionAsync(sp, kb.Id, DocumentVersionStatus.Uploaded, Now.AddMinutes(-30));
        var clock = Now;
        var claims = 0;

        // Each round: the Worker claims it and dies before any handler code runs; later the stale sweep fails it.
        for (var round = 0; round < 10; round++)
        {
            await using (var scope = sp.CreateAsyncScope())
            {
                if (await Queue(scope).ClaimNextAsync(clock, CancellationToken.None) is not null)
                {
                    claims++;
                }
            }

            clock = clock.AddMinutes(20);
            await using var sweepScope = sp.CreateAsyncScope();
            await Queue(sweepScope).RequeueStaleAsync(clock, TimeSpan.FromMinutes(15), CancellationToken.None);
        }

        Assert.Equal(3, claims);
        var stored = await ReadAsync(sp, poison.VersionId);
        Assert.Equal((DocumentVersionStatus.Failed, FailureReasonCodes.WorkerLost, 3), (stored.Status, stored.ErrorCode, stored.ProcessingAttempts));
    }

    [Fact]
    public async Task Migration_Applies_And_HasNoPendingModelChanges()
    {
        await using var sp = await MigratedAsync();
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(db.Database.HasPendingModelChanges());
        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.Contains("AddIndexingState", await db.Database.GetAppliedMigrationsAsync().ContinueWith(t => string.Join(',', t.Result)));
    }

    private static readonly string SharedHash = new('d', 64);

    /// <summary>
    /// A version that failed transiently and is due for a retry, whose content (hash) became active in the same knowledge base in
    /// the meantime through another version: claiming it would violate the unique active-hash index every single time.
    /// </summary>
    private async Task<Seeded> AddDuplicateRetryAsync(ServiceProvider sp, Guid kbId, DateTime createdAt)
    {
        var seeded = await AddVersionAsync(sp, kbId, DocumentVersionStatus.Uploaded, createdAt, (doc, id) =>
        {
            doc.StartProcessing(id, Now.AddMinutes(-30));
            doc.FailProcessing(id, FailureReasonCodes.EmbeddingUnavailable, Now.AddSeconds(-1));
        });
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.DocumentVersions.Where(v => v.Id == seeded.VersionId).ExecuteUpdateAsync(s => s.SetProperty(v => v.Sha256, SharedHash).SetProperty(v => v.CreatedAt, createdAt));
        return seeded;
    }

    private async Task<Seeded> AddActiveHolderAsync(ServiceProvider sp, Guid kbId)
    {
        var holder = await AddVersionAsync(sp, kbId, DocumentVersionStatus.Uploaded, Now, (doc, id) => doc.StartProcessing(id, Now));
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.DocumentVersions.Where(v => v.Id == holder.VersionId).ExecuteUpdateAsync(s => s.SetProperty(v => v.Sha256, SharedHash));
        return holder;
    }

    [Fact]
    public async Task Claim_RetryWhoseContentIsActiveElsewhere_IsRejectedAsDuplicateContent_NotSkippedForever()
    {
        await using var sp = await MigratedAsync();
        var kb = await AddKnowledgeBaseAsync(sp);
        var duplicate = await AddDuplicateRetryAsync(sp, kb.Id, Now.AddHours(-1));
        await AddActiveHolderAsync(sp, kb.Id);

        await using (var scope = sp.CreateAsyncScope())
        {
            Assert.Null(await Queue(scope).ClaimNextAsync(Now, CancellationToken.None));
        }

        var stored = await ReadAsync(sp, duplicate.VersionId);
        Assert.Equal((DocumentVersionStatus.Failed, FailureReasonCodes.DuplicateContent, 1), (stored.Status, stored.ErrorCode, stored.ProcessingAttempts));
        Assert.Null(stored.NextAttemptAt);

        await using var again = sp.CreateAsyncScope();
        Assert.Null(await Queue(again).ClaimNextAsync(Now.AddHours(1), CancellationToken.None)); // terminal: never a candidate again
        Assert.Equal(1, (await ReadAsync(sp, duplicate.VersionId)).ProcessingAttempts);
    }

    [Fact]
    public async Task Claim_ManyDuplicateRetries_DoNotStarveAGoodVersionBehindThem()
    {
        await using var sp = await MigratedAsync();
        var kb = await AddKnowledgeBaseAsync(sp);
        var duplicates = new List<Seeded>();
        for (var i = 0; i < 30; i++) // more than one claim window of candidates (25)
        {
            duplicates.Add(await AddDuplicateRetryAsync(sp, kb.Id, Now.AddHours(-2).AddMinutes(i)));
        }

        await AddActiveHolderAsync(sp, kb.Id);
        var good = await AddVersionAsync(sp, kb.Id, DocumentVersionStatus.Uploaded, Now);
        await SetCreatedAtAsync(sp, good.VersionId, Now.AddMinutes(-1));

        await using var scope = sp.CreateAsyncScope();
        var job = await Queue(scope).ClaimNextAsync(Now, CancellationToken.None);

        Assert.Equal(new IngestionJob(kb.Id, good.DocumentId, good.VersionId, 1), job);
        foreach (var duplicate in duplicates)
        {
            Assert.Equal(FailureReasonCodes.DuplicateContent, (await ReadAsync(sp, duplicate.VersionId)).ErrorCode);
        }
    }
}
