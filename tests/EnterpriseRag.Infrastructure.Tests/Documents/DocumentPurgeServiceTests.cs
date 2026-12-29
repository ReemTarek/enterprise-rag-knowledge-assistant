using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Documents;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Domain.Identity;
using EnterpriseRag.Domain.KnowledgeBases;
using EnterpriseRag.Infrastructure.Persistence;
using EnterpriseRag.Infrastructure.Tests.Persistence;
using EnterpriseRag.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;

namespace EnterpriseRag.Infrastructure.Tests.Documents;

[Collection(SqlServerCollection.Name)]
public sealed class DocumentPurgeServiceTests(SqlServerFixture fixture) : IDisposable
{
    private static readonly DateTime Now = new(2026, 7, 8, 9, 10, 11, DateTimeKind.Utc);
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rag-purge-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _ownerId = Guid.CreateVersion7();
    private readonly EnterpriseRag.Application.Tests.Fakes.InMemoryVectorStore Vectors = new();

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private ServiceProvider WorkerProvider(string connectionString, FakeDateTimeProvider clock, int intervalMinutes = 10)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = connectionString,
            ["Storage:Provider"] = "Local",
            ["Storage:Local:RootPath"] = _root,
            ["Storage:PurgeGraceMinutes"] = "60",
            ["Storage:PurgeIntervalMinutes"] = intervalMinutes.ToString(),
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDocumentPurge(configuration);
        services.AddSingleton<IDateTimeProvider>(clock); // last registration wins: deterministic time
        services.AddSingleton<IVectorStore>(Vectors);
        return services.BuildServiceProvider(validateScopes: true);
    }

    private async Task<(string Connection, Document Expired, Document Recent, Document Live)> SeedAsync()
    {
        var connection = fixture.NewDatabaseConnectionString();
        var clock = new FakeDateTimeProvider(Now);
        await using var sp = InfrastructureHarness.Build(connection, clock, currentUserId: _ownerId.ToString());
        await InfrastructureHarness.MigrateAsync(sp);
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var storage = new Infrastructure.Storage.LocalFileStorageService(_root);

        var owner = User.Create("owner@example.com", "Owner", "hash", GlobalRole.User, mustChangePassword: false);
        owner.Id = _ownerId;
        var kb = KnowledgeBase.Create("Docs", null, _ownerId);
        db.AddRange(owner, kb);

        async Task<Document> Doc(string title, DateTime? deletedAt)
        {
            var doc = Document.Create(kb.Id, title, _ownerId);
            var versionId = Guid.CreateVersion7();
            var key = StorageKeys.For(kb.Id, doc.Id, versionId);
            var version = doc.AddVersion(title + ".pdf", DetectedFileType.Pdf, key, Now);
            version.Id = versionId;
            doc.MarkVersionUploading(versionId);
            doc.MarkVersionUploaded(versionId, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(title))), 3);
            await storage.SaveAsync(key, new MemoryStream([1, 2, 3]), CancellationToken.None);
            if (deletedAt is not null)
            {
                doc.Delete(deletedAt.Value);
            }

            db.Add(doc);
            return doc;
        }

        var expired = await Doc("Expired", Now.AddMinutes(-61));
        var recent = await Doc("Recent", Now.AddMinutes(-5));
        var live = await Doc("Live", null);
        await db.SaveChangesAsync();
        return (connection, expired, recent, live);
    }

    [Fact]
    public async Task PurgeService_DeletesOnlyExpired_AgainstRealSqlAndLocalStorage()
    {
        var (connection, expired, recent, live) = await SeedAsync();
        await using var worker = WorkerProvider(connection, new FakeDateTimeProvider(Now));
        var service = worker.GetRequiredService<DocumentPurgeService>();

        var result = await service.RunOnceAsync(CancellationToken.None);

        Assert.Equal(new PurgeResult(1, 1, 0), result);
        var storage = new Infrastructure.Storage.LocalFileStorageService(_root);
        Assert.False(await storage.ExistsAsync(expired.Versions.Single().StorageKey, CancellationToken.None));
        Assert.True(await storage.ExistsAsync(recent.Versions.Single().StorageKey, CancellationToken.None));
        Assert.True(await storage.ExistsAsync(live.Versions.Single().StorageKey, CancellationToken.None));

        await using var scope = worker.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var remaining = await ((IAppDbContext)db).AllDocuments.Select(d => d.Id).ToListAsync();
        Assert.DoesNotContain(expired.Id, remaining);
        Assert.Contains(recent.Id, remaining);
        Assert.Contains(live.Id, remaining);
        Assert.Equal(0, await db.Set<DocumentVersion>().IgnoreQueryFilters().CountAsync(v => v.DocumentId == expired.Id));
        var audit = await db.AuditLogs.SingleAsync(a => a.Action == AuditActions.DocumentPurged);
        Assert.Null(audit.ActorId); // system context

        Assert.Equal(new PurgeResult(0, 0, 0), await service.RunOnceAsync(CancellationToken.None));
    }

    [Fact]
    public async Task PurgeService_RunOnce_AlsoSweepsSpoolFiles()
    {
        var (connection, _, _, _) = await SeedAsync();
        var staleTmp = Path.Combine(_root, "stale-upload.tmp");
        await File.WriteAllBytesAsync(staleTmp, [1]);
        File.SetLastWriteTimeUtc(staleTmp, Now.AddMinutes(-600));
        await using var worker = WorkerProvider(connection, new FakeDateTimeProvider(Now));

        await worker.GetRequiredService<DocumentPurgeService>().RunOnceAsync(CancellationToken.None);

        Assert.False(File.Exists(staleTmp));
    }

    [Fact]
    public async Task PurgeService_StillSweepsSpoolFiles_WhenPurgeHandlerThrows()
    {
        Directory.CreateDirectory(_root);
        var staleTmp = Path.Combine(_root, "stale-upload.tmp");
        await File.WriteAllBytesAsync(staleTmp, [1]);
        File.SetLastWriteTimeUtc(staleTmp, Now.AddMinutes(-600));
        await using var worker = WorkerProvider(
            "Server=127.0.0.1,1;Database=x;User Id=sa;Password=x;Connect Timeout=1;TrustServerCertificate=True", new FakeDateTimeProvider(Now));

        var result = await worker.GetRequiredService<DocumentPurgeService>().RunOnceAsync(CancellationToken.None);

        Assert.Null(result);
        Assert.False(File.Exists(staleTmp));
    }

    [Fact]
    public async Task PurgeService_Failure_IsSwallowed_AndReportedAsNull()
    {
        await using var worker = WorkerProvider(
            "Server=127.0.0.1,1;Database=x;User Id=sa;Password=x;Connect Timeout=1;TrustServerCertificate=True", new FakeDateTimeProvider(Now));
        var service = worker.GetRequiredService<DocumentPurgeService>();

        Assert.Null(await service.RunOnceAsync(CancellationToken.None));
    }

    [Fact]
    public async Task PurgeService_AsHostedService_RunsImmediately_AndStopsOnCancellation()
    {
        var (connection, expired, _, _) = await SeedAsync();
        await using var worker = WorkerProvider(connection, new FakeDateTimeProvider(Now), intervalMinutes: 60);
        var hosted = worker.GetServices<IHostedService>().OfType<DocumentPurgeService>().Single();

        await hosted.StartAsync(CancellationToken.None);
        var storage = new Infrastructure.Storage.LocalFileStorageService(_root);
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (await storage.ExistsAsync(expired.Versions.Single().StorageKey, CancellationToken.None) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(100);
        }

        await hosted.StopAsync(CancellationToken.None);
        Assert.False(await storage.ExistsAsync(expired.Versions.Single().StorageKey, CancellationToken.None));
    }

    [Fact]
    public async Task PurgeService_RemovesVectorsAndChunkRows_OfExpiredDocumentsAndOfExpiredKnowledgeBases_AgainstRealSql()
    {
        var (connection, expired, recent, live) = await SeedAsync();
        Guid configId, deletedKbDocId, deletedKbId;
        string collection;
        await using (var sp = InfrastructureHarness.Build(connection, new FakeDateTimeProvider(Now), currentUserId: _ownerId.ToString()))
        await using (var scope = sp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var config = EnterpriseRag.Domain.Indexing.IndexConfiguration.Create("m", 4, 700, 100, EnterpriseRag.Domain.Indexing.IndexConfigurationStatus.Active, Now);
            db.Add(config);
            var kb = KnowledgeBase.Create("Doomed", null, _ownerId);
            db.Add(kb);
            var doc = Document.Create(kb.Id, "Orphan of a deleted KB", _ownerId);
            var versionId = Guid.CreateVersion7();
            var version = doc.AddVersion("x.pdf", DetectedFileType.Pdf, StorageKeys.For(kb.Id, doc.Id, versionId), Now);
            version.Id = versionId;
            db.Add(doc);
            await db.SaveChangesAsync();
            kb.MarkDeleted(Now.AddMinutes(-90));
            await db.SaveChangesAsync();
            configId = config.Id;
            collection = config.CollectionName;
            deletedKbDocId = doc.Id;
            deletedKbId = kb.Id;
            await Vectors.EnsureCollectionAsync(collection, 4, CancellationToken.None);
            foreach (var (kbId, docId, vId) in new[] { (expired.KnowledgeBaseId, expired.Id, expired.Versions.Single().Id), (recent.KnowledgeBaseId, recent.Id, recent.Versions.Single().Id), (kb.Id, doc.Id, versionId) })
            {
                await Vectors.UpsertAsync(collection, [new VectorPoint(Guid.NewGuid(), new float[4], new ChunkPayload(kbId, docId, vId, 0, true, "t", null, null, "H"))], CancellationToken.None);
                db.Add(EnterpriseRag.Domain.Indexing.DocumentChunk.Create(kbId, docId, vId, configId, 0, 2, null, null, "H", new string('a', 64)));
            }

            await db.SaveChangesAsync();
        }

        await using var worker = WorkerProvider(connection, new FakeDateTimeProvider(Now));
        var result = await worker.GetRequiredService<DocumentPurgeService>().RunOnceAsync(CancellationToken.None);

        Assert.Equal(2, result!.DocumentsPurged); // the expired document and the document of the long-deleted knowledge base
        var left = Vectors.Snapshot(collection);
        Assert.Equal([recent.Id], left.Select(p => p.Payload.DocumentId)); // only the recently deleted (still in grace) one keeps its vector
        await using var check = worker.CreateAsyncScope();
        var checkDb = check.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal([recent.Id], await checkDb.DocumentChunks.AsNoTracking().Select(c => c.DocumentId).ToListAsync());
        Assert.DoesNotContain(deletedKbDocId, await ((IAppDbContext)checkDb).AllDocuments.Select(d => d.Id).ToListAsync());
        Assert.NotEqual(Guid.Empty, deletedKbId);
    }
}
