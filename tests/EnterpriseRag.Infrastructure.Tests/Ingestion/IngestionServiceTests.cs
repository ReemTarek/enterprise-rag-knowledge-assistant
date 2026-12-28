using System.Text;
using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Documents;
using EnterpriseRag.Application.Indexing;
using EnterpriseRag.Application.Tests.Fakes;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Domain.Identity;
using EnterpriseRag.Domain.KnowledgeBases;
using EnterpriseRag.Infrastructure.Persistence;
using EnterpriseRag.Infrastructure.Tests.Persistence;
using EnterpriseRag.Worker;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EnterpriseRag.Infrastructure.Tests.Ingestion;

[Collection(SqlServerCollection.Name)]
public sealed class IngestionServiceTests(SqlServerFixture fixture) : IDisposable
{
    private const string Secret = "TOP-SECRET-PAYLOAD-9f3a";
    private static readonly DateTime Start = new(2026, 12, 28, 10, 0, 0, DateTimeKind.Utc);

    private readonly string _root = Path.Combine(Path.GetTempPath(), "rag-ingest-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _ownerId = Guid.CreateVersion7();
    private readonly CapturingLoggerProvider _logs = new();
    private readonly FakeDateTimeProvider _clock = new(Start);
    private readonly InMemoryVectorStore _vectors = new();
    private readonly FakeEmbeddingService _embeddings = new(dimensions: 16);
    private string HeartbeatPath => Path.Combine(_root, "heartbeat");

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private ServiceProvider Provider(string connection, string model = "fake-embedding", Action<IServiceCollection>? configure = null, string? heartbeat = null)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = connection,
            ["Storage:Provider"] = "Local",
            ["Storage:Local:RootPath"] = Path.Combine(_root, "docs"),
            ["Ai:Ollama:EmbeddingModel"] = model,
            ["Ai:Ollama:EmbeddingDimensions"] = "16",
            ["Rag:ChunkSize"] = "50",
            ["Rag:ChunkOverlap"] = "10",
            ["Ingestion:HeartbeatPath"] = heartbeat ?? HeartbeatPath,
            ["Ingestion:BatchSize"] = "4",
            ["Ingestion:RetryBackoffSeconds"] = "30",
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(_logs).SetMinimumLevel(LogLevel.Debug));
        services.AddDocumentPurge(configuration);
        services.AddIngestion(configuration);
        services.AddSingleton<IDateTimeProvider>(_clock); // last registration wins: deterministic time
        services.AddSingleton<IEmbeddingService>(_embeddings);
        services.AddSingleton<IVectorStore>(_vectors);
        configure?.Invoke(services);
        return services.BuildServiceProvider(validateScopes: true);
    }

    private async Task<string> NewDatabaseAsync()
    {
        var connection = fixture.NewDatabaseConnectionString();
        await using var sp = InfrastructureHarness.Build(connection, _clock, currentUserId: _ownerId.ToString());
        await InfrastructureHarness.MigrateAsync(sp);
        return connection;
    }

    private sealed record Seeded(Guid Kb, Guid Doc, Guid Version);

    private async Task<Seeded> AddTxtAsync(string connection, string text, Guid? kbId = null, bool deleteDocument = false)
    {
        await using var sp = Provider(connection);
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (kbId is null)
        {
            var owner = User.Create($"owner-{Guid.NewGuid():N}@example.com", "Owner", "hash", GlobalRole.User, mustChangePassword: false);
            owner.Id = _ownerId;
            if (!await db.Users.AnyAsync(u => u.Id == _ownerId))
            {
                db.Add(owner);
            }

            var kb = KnowledgeBase.Create("KB " + Guid.NewGuid().ToString("N"), null, _ownerId);
            db.Add(kb);
            await db.SaveChangesAsync();
            kbId = kb.Id;
        }

        var bytes = Encoding.UTF8.GetBytes(text);
        var doc = Document.Create(kbId.Value, "Doc " + Guid.NewGuid().ToString("N")[..6], _ownerId);
        var versionId = Guid.CreateVersion7();
        var key = StorageKeys.For(kbId.Value, doc.Id, versionId);
        var version = doc.AddVersion("notes.txt", DetectedFileType.Txt, key, _clock.UtcNow);
        version.Id = versionId;
        doc.MarkVersionUploading(versionId);
        doc.MarkVersionUploaded(versionId, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)), bytes.Length);
        await scope.ServiceProvider.GetRequiredService<IFileStorageService>().SaveAsync(key, new MemoryStream(bytes), CancellationToken.None);
        db.Add(doc);
        await db.SaveChangesAsync();
        if (deleteDocument)
        {
            doc.Delete(_clock.UtcNow);
            await db.SaveChangesAsync();
        }

        return new Seeded(kbId.Value, doc.Id, versionId);
    }

    private static async Task<DocumentVersion> VersionAsync(ServiceProvider sp, Guid versionId)
    {
        await using var scope = sp.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().DocumentVersions.AsNoTracking().SingleAsync(v => v.Id == versionId);
    }

    private static async Task<DocumentVersionStatus> WaitForAsync(ServiceProvider sp, Guid versionId, DocumentVersionStatus expected, TimeSpan timeout)
    {
        var deadline = DateTime.UtcNow + timeout;
        while (true)
        {
            var status = (await VersionAsync(sp, versionId)).Status;
            if (status == expected || DateTime.UtcNow > deadline)
            {
                return status;
            }

            await Task.Delay(100);
        }
    }

    [Fact]
    public async Task IngestionService_IndexesUploadedDocumentEndToEnd()
    {
        var connection = await NewDatabaseAsync();
        var seeded = await AddTxtAsync(connection, "Annual leave is thirty days. Urlaub: Straße und Übergrößen.\n\nمرحبا بكم في نظام المعرفة.");
        await using var sp = Provider(connection);
        var service = sp.GetRequiredService<IngestionService>();

        await service.StartAsync(CancellationToken.None); // the real hosted loop, polling SQL
        var status = await WaitForAsync(sp, seeded.Version, DocumentVersionStatus.Indexed, TimeSpan.FromSeconds(30));
        await service.StopAsync(CancellationToken.None);

        Assert.Equal(DocumentVersionStatus.Indexed, status);
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var document = await db.Documents.AsNoTracking().SingleAsync(d => d.Id == seeded.Doc);
        Assert.Equal(seeded.Version, document.IndexedVersionId);
        var config = await db.IndexConfigurations.AsNoTracking().SingleAsync();
        var points = _vectors.Snapshot(config.CollectionName);
        Assert.NotEmpty(points);
        Assert.All(points, p => Assert.True(p.Payload.IsActive));
        Assert.Contains(points, p => p.Payload.Text.Contains("Übergrößen"));
        Assert.Contains(points, p => p.Payload.Text.Contains("مرحبا"));
        Assert.Equal(points.Count, await db.DocumentChunks.CountAsync(c => c.VersionId == seeded.Version));
        Assert.Equal(1, await db.AuditLogs.CountAsync(a => a.Action == "document.indexed"));
    }

    [Fact]
    public async Task IngestionService_PoisonJobException_DoesNotStopTheLoop()
    {
        var connection = await NewDatabaseAsync();
        var poison = await AddTxtAsync(connection, "first document");
        var healthy = await AddTxtAsync(connection, "second document with different words", poison.Kb);
        FlakyDocumentQueries flaky = null!;
        await using var sp = Provider(connection, configure: s => s.AddSingleton<IAsyncQueryExecutor>(_ => flaky = new FlakyDocumentQueries { FailNext = 1 }));
        var service = sp.GetRequiredService<IngestionService>();
        await using (var scope0 = sp.CreateAsyncScope())
        {
            var db0 = scope0.ServiceProvider.GetRequiredService<AppDbContext>();
            await db0.DocumentVersions.Where(v => v.Id == poison.Version).ExecuteUpdateAsync(s => s.SetProperty(v => v.CreatedAt, new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc)));
        } // the audit interceptor stamps CreatedAt; make the order explicit so "first" is really claimed first

        var first = await service.RunOnceAsync(CancellationToken.None); // the handler blows up on the first document
        var second = await service.RunOnceAsync(CancellationToken.None); // the loop is still alive and handles the next one

        Assert.Equal(IngestionIteration.Handled, first);
        Assert.Equal(IngestionIteration.Handled, second);
        Assert.Equal(DocumentVersionStatus.Processing, (await VersionAsync(sp, poison.Version)).Status); // left for the stale sweep
        Assert.Equal(1, (await VersionAsync(sp, poison.Version)).ProcessingAttempts);
        Assert.Equal(DocumentVersionStatus.Indexed, (await VersionAsync(sp, healthy.Version)).Status);
        Assert.Contains(_logs.Entries, e => e.Level == LogLevel.Error && e.Message.Contains(nameof(InvalidOperationException)));
        Assert.Equal(0, flaky.FailNext);
    }

    [Fact]
    public async Task IngestionService_OnIndexMismatch_WhenTheRebuildCannotFinish_ClaimsNothing_AndKeepsDocumentsUploaded()
    {
        var connection = await NewDatabaseAsync();
        var seeded = await AddTxtAsync(connection, "waiting for the right model");
        await using (var first = Provider(connection)) // the index is built with the original model
        {
            Assert.Equal(IngestionIteration.Handled, await first.GetRequiredService<IngestionService>().RunOnceAsync(CancellationToken.None));
        }

        var another = await AddTxtAsync(connection, "added after the model changed", seeded.Kb);
        _embeddings.FailWith = new DependencyUnavailableException(FailureReasonCodes.EmbeddingUnavailable); // the new model cannot embed (yet)
        var calls = _embeddings.CallCount;
        await using var sp = Provider(connection, model: "another-embedding-model");
        var service = sp.GetRequiredService<IngestionService>();

        var iterations = new List<IngestionIteration>();
        for (var i = 0; i < 3; i++)
        {
            iterations.Add(await service.RunOnceAsync(CancellationToken.None));
        }

        Assert.All(iterations, i => Assert.Equal(IngestionIteration.Paused, i));
        Assert.Equal(DocumentVersionStatus.Uploaded, (await VersionAsync(sp, another.Version)).Status);
        Assert.Equal(0, (await VersionAsync(sp, another.Version)).ProcessingAttempts);
        Assert.True(_embeddings.CallCount > calls); // the rebuild tried
        var warnings = _logs.Entries.Where(e => e.Level == LogLevel.Warning && e.Message.Contains("embedding_unavailable")).ToList();
        Assert.Single(warnings); // once per minute, codes only
        await using (var scope = sp.CreateAsyncScope())
        {
            var configs = await scope.ServiceProvider.GetRequiredService<AppDbContext>().IndexConfigurations.AsNoTracking().ToListAsync();
            Assert.Equal("fake-embedding", Assert.Single(configs, c => c.Status == Domain.Indexing.IndexConfigurationStatus.Active).EmbeddingModel); // never switched
            Assert.Single(configs, c => c.Status == Domain.Indexing.IndexConfigurationStatus.Building);
        }

        _clock.UtcNow = _clock.UtcNow.AddMinutes(2);
        await service.RunOnceAsync(CancellationToken.None);
        Assert.Equal(2, _logs.Entries.Count(e => e.Level == LogLevel.Warning && e.Message.Contains("embedding_unavailable")));
    }

    [Fact]
    public async Task IngestionService_ModelChange_RebuildsTheIndexFromStoredFiles_ThenResumesIngesting()
    {
        var connection = await NewDatabaseAsync();
        var seeded = await AddTxtAsync(connection, "Annual leave is thirty days for every employee.");
        await using (var first = Provider(connection))
        {
            await first.GetRequiredService<IngestionService>().RunOnceAsync(CancellationToken.None);
        }

        var another = await AddTxtAsync(connection, "added after the model changed", seeded.Kb);
        await using var sp = Provider(connection, model: "another-embedding-model");
        var service = sp.GetRequiredService<IngestionService>();

        var result = await service.RunOnceAsync(CancellationToken.None);

        Assert.Equal(IngestionIteration.Handled, result); // rebuilt, then claimed the waiting document in the same pass
        Assert.Equal(DocumentVersionStatus.Indexed, (await VersionAsync(sp, another.Version)).Status);
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var configs = await db.IndexConfigurations.AsNoTracking().ToListAsync();
        var active = Assert.Single(configs, c => c.Status == Domain.Indexing.IndexConfigurationStatus.Active);
        Assert.Equal("another-embedding-model", active.EmbeddingModel);
        Assert.Equal(Domain.Indexing.IndexConfigurationStatus.Retired, Assert.Single(configs, c => c.EmbeddingModel == "fake-embedding").Status);
        var points = _vectors.Snapshot(active.CollectionName);
        Assert.Contains(points, p => p.Payload.VersionId == seeded.Version && p.Payload.Text.Contains("thirty days"));
        Assert.Contains(points, p => p.Payload.VersionId == another.Version);
        Assert.All(points, p => Assert.True(p.Payload.IsActive));
        Assert.Equal((await db.Documents.AsNoTracking().SingleAsync(d => d.Id == seeded.Doc)).IndexedVersionId, seeded.Version);
        Assert.Empty(await db.DocumentChunks.AsNoTracking().Where(c => c.IndexConfigurationId != active.Id).ToListAsync());
    }

    [Fact]
    public async Task IngestionService_LostActiveCollection_IsRebuiltFromStoredFiles()
    {
        var connection = await NewDatabaseAsync();
        var seeded = await AddTxtAsync(connection, "Contents that must survive a vector store volume reset.");
        await using var sp = Provider(connection);
        var service = sp.GetRequiredService<IngestionService>();
        await service.RunOnceAsync(CancellationToken.None);
        string lost;
        await using (var scope = sp.CreateAsyncScope())
        {
            lost = (await scope.ServiceProvider.GetRequiredService<AppDbContext>().IndexConfigurations.AsNoTracking().SingleAsync()).CollectionName;
        }

        await _vectors.DeleteCollectionAsync(lost, CancellationToken.None); // the Qdrant volume was reset
        _clock.UtcNow = _clock.UtcNow.AddMinutes(2);

        await service.RunOnceAsync(CancellationToken.None);

        await using var scope2 = sp.CreateAsyncScope();
        var active = await scope2.ServiceProvider.GetRequiredService<AppDbContext>().IndexConfigurations.AsNoTracking().SingleAsync(c => c.Status == Domain.Indexing.IndexConfigurationStatus.Active);
        Assert.NotEqual(lost, active.CollectionName);
        Assert.Contains(_vectors.Snapshot(active.CollectionName), p => p.Payload.VersionId == seeded.Version && p.Payload.IsActive);
    }

    [Fact]
    public async Task IngestionService_AfterTheSweepFailsAVersionForGood_ItsActiveVectorsAreRemoved()
    {
        var connection = await NewDatabaseAsync();
        var first = await AddTxtAsync(connection, "the first document creates the index");
        await using var sp = Provider(connection);
        var service = sp.GetRequiredService<IngestionService>();
        await service.RunOnceAsync(CancellationToken.None);
        var lost = await AddTxtAsync(connection, "a worker died while indexing this one", first.Kb);
        await using (var scope = sp.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var config = await db.IndexConfigurations.AsNoTracking().SingleAsync();
            // The last attempt crashed right after the vectors were activated: Processing, attempts used up, silent for an hour.
            await db.DocumentVersions.Where(v => v.Id == lost.Version).ExecuteUpdateAsync(s => s
                .SetProperty(v => v.Status, DocumentVersionStatus.Processing)
                .SetProperty(v => v.ProcessingAttempts, 3)
                .SetProperty(v => v.ProcessingStartedAt, Start.AddHours(-1)));
            await _vectors.UpsertAsync(config.CollectionName, [new VectorPoint(Guid.NewGuid(), new float[16],
                new ChunkPayload(lost.Kb, lost.Doc, lost.Version, 0, IsActive: true, "text", null, null, null))], CancellationToken.None);
            Assert.Equal(1, await _vectors.CountByVersionAsync(config.CollectionName, lost.Version, CancellationToken.None));
        }

        _clock.UtcNow = Start.AddMinutes(2);
        await service.RunOnceAsync(CancellationToken.None); // housekeeping: sweep, then reconcile

        var version = await VersionAsync(sp, lost.Version);
        Assert.Equal((DocumentVersionStatus.Failed, FailureReasonCodes.WorkerLost), (version.Status, version.ErrorCode));
        await using var scope2 = sp.CreateAsyncScope();
        var collection = (await scope2.ServiceProvider.GetRequiredService<AppDbContext>().IndexConfigurations.AsNoTracking().SingleAsync()).CollectionName;
        Assert.Equal(0, await _vectors.CountByVersionAsync(collection, lost.Version, CancellationToken.None));
    }

    [Fact]
    public async Task IngestionService_Cancellation_LeavesProcessingForTheSweep()
    {
        var connection = await NewDatabaseAsync();
        var seeded = await AddTxtAsync(connection, "interrupted by shutdown");
        await using var sp = Provider(connection);
        var service = sp.GetRequiredService<IngestionService>();
        using var cts = new CancellationTokenSource();
        _embeddings.FailWith = new OperationCanceledException(cts.Token);
        _embeddings.OnCall = () => cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.RunOnceAsync(cts.Token));

        var stuck = await VersionAsync(sp, seeded.Version);
        Assert.Equal((DocumentVersionStatus.Processing, 1), (stuck.Status, stuck.ProcessingAttempts));

        // After the claim timeout the sweep fails it with worker_lost and the next iteration retries it.
        _embeddings.FailWith = null;
        _embeddings.OnCall = null;
        _clock.UtcNow = _clock.UtcNow.AddMinutes(16);
        await service.RunOnceAsync(CancellationToken.None);
        Assert.Equal(DocumentVersionStatus.Indexed, (await VersionAsync(sp, seeded.Version)).Status);
        Assert.Equal(2, (await VersionAsync(sp, seeded.Version)).ProcessingAttempts);
    }

    [Fact]
    public async Task IngestionService_TouchesHeartbeatEachIteration()
    {
        var connection = await NewDatabaseAsync();
        await using var sp = Provider(connection);
        var service = sp.GetRequiredService<IngestionService>();

        Assert.Equal(IngestionIteration.Idle, await service.RunOnceAsync(CancellationToken.None));
        Assert.True(File.Exists(HeartbeatPath));
        File.SetLastWriteTimeUtc(HeartbeatPath, DateTime.UtcNow.AddHours(-1));

        await service.RunOnceAsync(CancellationToken.None);

        Assert.True(File.GetLastWriteTimeUtc(HeartbeatPath) > DateTime.UtcNow.AddMinutes(-1));
    }

    [Fact]
    public async Task IngestionService_HeartbeatDisabledOrUnwritable_NeverStopsTheLoop()
    {
        var connection = await NewDatabaseAsync();
        await using var disabled = Provider(connection, heartbeat: "");
        Assert.Equal(IngestionIteration.Idle, await disabled.GetRequiredService<IngestionService>().RunOnceAsync(CancellationToken.None));
        Assert.False(File.Exists(HeartbeatPath));

        var blocker = Path.Combine(_root, "a-file");
        Directory.CreateDirectory(_root);
        await File.WriteAllTextAsync(blocker, "x");
        await using var unwritable = Provider(connection, heartbeat: Path.Combine(blocker, "sub", "heartbeat")); // parent is a file
        Assert.Equal(IngestionIteration.Idle, await unwritable.GetRequiredService<IngestionService>().RunOnceAsync(CancellationToken.None));
    }

    [Fact]
    public async Task IngestionService_Logs_NeverContainDocumentText()
    {
        var connection = await NewDatabaseAsync();
        var ok = await AddTxtAsync(connection, $"{Secret} is in the readable document");
        var broken = await AddTxtAsync(connection, "   \n  ", ok.Kb); // no text: fails with a reason code
        await using var sp = Provider(connection);
        var service = sp.GetRequiredService<IngestionService>();

        await service.RunOnceAsync(CancellationToken.None);
        await service.RunOnceAsync(CancellationToken.None);
        await service.RunOnceAsync(CancellationToken.None);

        Assert.Equal(DocumentVersionStatus.Indexed, (await VersionAsync(sp, ok.Version)).Status);
        var failed = await VersionAsync(sp, broken.Version);
        Assert.Equal((DocumentVersionStatus.Failed, FailureReasonCodes.NoText), (failed.Status, failed.ErrorCode));
        Assert.NotEmpty(_logs.Entries);
        Assert.All(_logs.Entries, e =>
        {
            Assert.DoesNotContain(Secret, e.Message);
            Assert.DoesNotContain(Secret, e.Exception ?? "");
        });
        await using var scope = sp.CreateAsyncScope();
        var audits = await scope.ServiceProvider.GetRequiredService<AppDbContext>().AuditLogs.AsNoTracking().ToListAsync();
        Assert.All(audits, a => Assert.DoesNotContain(Secret, a.DetailsJson ?? ""));
    }

    [Fact]
    public async Task IngestionService_SkipsDeletedDocuments()
    {
        var connection = await NewDatabaseAsync();
        var deleted = await AddTxtAsync(connection, "to be removed", deleteDocument: true);
        await using var sp = Provider(connection);

        Assert.Equal(IngestionIteration.Idle, await sp.GetRequiredService<IngestionService>().RunOnceAsync(CancellationToken.None));
        Assert.Equal(DocumentVersionStatus.Deleting, (await VersionAsync(sp, deleted.Version)).Status);
    }

    /// <summary>Makes the next document load of the handler throw, like a database hiccup in the middle of a job.</summary>
    private sealed class FlakyDocumentQueries : IAsyncQueryExecutor
    {
        private readonly EfAsyncQueryExecutor _inner = new();

        public int FailNext { get; set; }

        public Task<List<T>> ToListAsync<T>(IQueryable<T> query, CancellationToken ct) => _inner.ToListAsync(query, ct);

        public Task<T?> FirstOrDefaultAsync<T>(IQueryable<T> query, CancellationToken ct)
        {
            if (typeof(T) == typeof(Document) && FailNext > 0)
            {
                FailNext--;
                throw new InvalidOperationException("simulated database failure");
            }

            return _inner.FirstOrDefaultAsync(query, ct);
        }

        public Task<bool> AnyAsync<T>(IQueryable<T> query, CancellationToken ct) => _inner.AnyAsync(query, ct);

        public Task<int> CountAsync<T>(IQueryable<T> query, CancellationToken ct) => _inner.CountAsync(query, ct);
    }
}

public sealed class CapturingLoggerProvider : ILoggerProvider
{
    public sealed record Entry(LogLevel Level, string Message, string? Exception);

    private readonly List<Entry> _entries = [];

    public IReadOnlyList<Entry> Entries
    {
        get
        {
            lock (_entries)
            {
                return _entries.ToList();
            }
        }
    }

    public ILogger CreateLogger(string categoryName) => new Capture(this);

    public void Dispose()
    {
    }

    private sealed class Capture(CapturingLoggerProvider owner) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (owner._entries)
            {
                owner._entries.Add(new Entry(logLevel, formatter(state, exception), exception?.ToString()));
            }
        }
    }
}

public sealed class IngestionStartupValidationTests
{
    private static ServiceProvider Provider(string claimMinutes)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Database:ConnectionString"] = "Server=127.0.0.1,1;Database=x;User Id=sa;Password=x;Encrypt=False",
            ["Storage:Provider"] = "Local",
            ["Storage:Local:RootPath"] = Path.Combine(Path.GetTempPath(), "rag-validation-" + Guid.NewGuid().ToString("N")),
            ["Ai:Ollama:EmbeddingDimensions"] = "16",
            ["Ingestion:ClaimTimeoutMinutes"] = claimMinutes,
        }).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDocumentPurge(configuration);
        services.AddIngestion(configuration);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void ClaimTimeoutBelowExtractionPlusEmbeddingBatch_FailsOptionsValidation()
    {
        using var sp = Provider("5");

        var ex = Assert.Throws<Microsoft.Extensions.Options.OptionsValidationException>(
            () => sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<EnterpriseRag.Shared.Options.IngestionOptions>>().Value);

        Assert.Contains("ClaimTimeoutMinutes", ex.Message);
    }

    [Fact]
    public void DefaultTimeouts_PassOptionsValidation()
    {
        using var sp = Provider("15");

        Assert.Equal(15, sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<EnterpriseRag.Shared.Options.IngestionOptions>>().Value.ClaimTimeoutMinutes);
    }
}
