using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Documents;
using EnterpriseRag.Application.Indexing;
using EnterpriseRag.Application.Tests.Fakes;
using EnterpriseRag.Domain.Audit;
using EnterpriseRag.Domain.Conversations;
using EnterpriseRag.Domain.Common;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Domain.Identity;
using EnterpriseRag.Domain.Indexing;
using EnterpriseRag.Domain.KnowledgeBases;
using EnterpriseRag.Infrastructure.Persistence;
using EnterpriseRag.Shared.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseRag.Infrastructure.Tests.Persistence;

[Collection(SqlServerCollection.Name)]
public sealed class IndexingPersistenceTests(SqlServerFixture fixture)
{
    private static readonly DateTime FixedNow = new(2026, 12, 20, 9, 10, 11, DateTimeKind.Utc);
    private static readonly string Sha = new('c', 64);

    private readonly Guid _ownerId = Guid.CreateVersion7();

    private async Task<ServiceProvider> MigratedAsync()
    {
        var sp = InfrastructureHarness.Build(fixture.NewDatabaseConnectionString(), new FakeDateTimeProvider(FixedNow), currentUserId: _ownerId.ToString());
        await InfrastructureHarness.MigrateAsync(sp);
        return sp;
    }

    private static async Task InScopeAsync(IServiceProvider sp, Func<IAppDbContext, IAsyncQueryExecutor, IServiceProvider, Task> action)
    {
        await using var scope = sp.CreateAsyncScope();
        await action(scope.ServiceProvider.GetRequiredService<IAppDbContext>(), scope.ServiceProvider.GetRequiredService<IAsyncQueryExecutor>(), scope.ServiceProvider);
    }

    private static IndexConfiguration NewConfig(IndexConfigurationStatus status, string model = "bge-m3", int dims = 1024) =>
        IndexConfiguration.Create(model, dims, 700, 100, status, FixedNow);

    private static async Task SaveAsync(IServiceProvider sp, params Entity[] entities) =>
        await InScopeAsync(sp, async (db, _, _) =>
        {
            foreach (var entity in entities)
            {
                db.Add((dynamic)entity); // runtime type: IAppDbContext.Add<T> maps by T
            }

            await db.SaveChangesAsync(CancellationToken.None);
        });

    /// <summary>A knowledge base with one document and one version (chunk rows reference the version).</summary>
    private async Task<(Guid Kb, Guid Doc, Guid Version)> AddVersionAsync(IServiceProvider sp)
    {
        var owner = User.Create($"owner-{Guid.NewGuid():N}@example.com", "Owner", "hash", GlobalRole.User, mustChangePassword: false);
        owner.Id = _ownerId;
        var kb = KnowledgeBase.Create("Docs " + Guid.NewGuid().ToString("N"), null, _ownerId);
        var doc = Document.Create(kb.Id, "Handbook", _ownerId);
        var versionId = Guid.CreateVersion7();
        var version = doc.AddVersion("h.pdf", DetectedFileType.Pdf, StorageKeys.For(kb.Id, doc.Id, versionId), FixedNow);
        version.Id = versionId;
        await InScopeAsync(sp, async (db, query, _) =>
        {
            if (!await query.AnyAsync(db.Users.Where(u => u.Id == _ownerId), CancellationToken.None))
            {
                db.Add(owner);
            }

            db.Add(kb);
            db.Add(doc);
            await db.SaveChangesAsync(CancellationToken.None);
        });
        return (kb.Id, doc.Id, versionId);
    }

    private static DocumentChunk NewChunk((Guid Kb, Guid Doc, Guid Version) v, Guid configId, int index) =>
        DocumentChunk.Create(v.Kb, v.Doc, v.Version, configId, index, 50, 1, 1, "H", Sha);

    [Fact]
    public async Task Migration_Applies_And_HasNoPendingModelChanges()
    {
        await using var sp = await MigratedAsync();
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.False(db.Database.HasPendingModelChanges());
        Assert.Contains(await db.Database.GetAppliedMigrationsAsync(), m => m.EndsWith("_AddIndexConfigurationAndChunks", StringComparison.Ordinal));
        Assert.Single(typeof(AppDbContext).Assembly.GetTypes(), t => t.Name == "AddIndexConfigurationAndChunks");
        Assert.False(await db.Set<IndexConfiguration>().AnyAsync());
        Assert.False(await db.Set<DocumentChunk>().AnyAsync());

        var filters = await db.Database.SqlQueryRaw<string>(
                "SELECT filter_definition AS [Value] FROM sys.indexes WHERE object_id = OBJECT_ID('IndexConfigurations') AND is_unique = 1 AND filter_definition IS NOT NULL ORDER BY filter_definition")
            .ToListAsync();
        Assert.Equal(["([Status]=(0))", "([Status]=(1))"], filters);
        Assert.Equal(1, await db.Database.SqlQueryRaw<int>(
            "SELECT COUNT(*) AS [Value] FROM sys.indexes WHERE object_id = OBJECT_ID('DocumentChunks') AND is_unique = 1 AND is_primary_key = 0").SingleAsync());
    }

    [Fact]
    public async Task IndexConfiguration_RoundTrips_WithUtcKinds_AndAudit()
    {
        await using var sp = await MigratedAsync();
        var config = NewConfig(IndexConfigurationStatus.Active);
        await SaveAsync(sp, config);

        await InScopeAsync(sp, async (db, query, _) =>
        {
            var loaded = (await query.FirstOrDefaultAsync(db.IndexConfigurations.Where(c => c.Id == config.Id), CancellationToken.None))!;
            Assert.Equal((config.CollectionName, "bge-m3", 1024, 700, 100), (loaded.CollectionName, loaded.EmbeddingModel, loaded.Dimensions, loaded.ChunkSize, loaded.ChunkOverlap));
            Assert.Equal(IndexConfigurationStatus.Active, loaded.Status);
            Assert.Equal(FixedNow, loaded.ActivatedAt);
            Assert.Equal(DateTimeKind.Utc, loaded.ActivatedAt!.Value.Kind);
            Assert.Equal(DateTimeKind.Utc, loaded.CreatedAt.Kind);
            Assert.Equal(_ownerId.ToString(), loaded.CreatedBy);
        });
    }

    [Fact]
    public async Task SecondActiveConfiguration_ThrowsConflict()
    {
        await using var sp = await MigratedAsync();
        await SaveAsync(sp, NewConfig(IndexConfigurationStatus.Active));

        await Assert.ThrowsAsync<ConflictException>(() => SaveAsync(sp, NewConfig(IndexConfigurationStatus.Active, "other", 768)));
    }

    [Fact]
    public async Task SecondBuildingConfiguration_ThrowsConflict_ButOneActiveAndOneBuildingCoexist()
    {
        await using var sp = await MigratedAsync();
        await SaveAsync(sp, NewConfig(IndexConfigurationStatus.Active), NewConfig(IndexConfigurationStatus.Building, "other", 768));

        await Assert.ThrowsAsync<ConflictException>(() => SaveAsync(sp, NewConfig(IndexConfigurationStatus.Building, "third", 512)));
    }

    [Fact]
    public async Task ManyRetiredConfigurations_AreAllowed()
    {
        await using var sp = await MigratedAsync();
        var a = NewConfig(IndexConfigurationStatus.Building);
        var b = NewConfig(IndexConfigurationStatus.Building, "m2", 768);
        a.Retire();
        b.Retire();

        await SaveAsync(sp, a, b);

        await InScopeAsync(sp, async (db, query, _) =>
            Assert.Equal(2, await query.CountAsync(db.IndexConfigurations.Where(c => c.Status == IndexConfigurationStatus.Retired), CancellationToken.None)));
    }

    [Fact]
    public async Task DocumentChunk_DuplicateVersionConfigIndex_ThrowsConflict()
    {
        await using var sp = await MigratedAsync();
        var config = NewConfig(IndexConfigurationStatus.Active);
        var v = await AddVersionAsync(sp);
        await SaveAsync(sp, config);
        await SaveAsync(sp, NewChunk(v, config.Id, 0));

        await Assert.ThrowsAsync<ConflictException>(() => SaveAsync(sp, NewChunk(v, config.Id, 0)));
        await SaveAsync(sp, NewChunk(v, config.Id, 1)); // another index is fine
    }

    [Fact]
    public async Task DocumentChunk_SameIndexUnderAnotherConfiguration_IsAllowed()
    {
        await using var sp = await MigratedAsync();
        var active = NewConfig(IndexConfigurationStatus.Active);
        var building = NewConfig(IndexConfigurationStatus.Building, "m2", 768);
        var v = await AddVersionAsync(sp);
        await SaveAsync(sp, active, building);

        await SaveAsync(sp, NewChunk(v, active.Id, 0), NewChunk(v, building.Id, 0));

        await InScopeAsync(sp, async (db, query, _) => Assert.Equal(2, await query.CountAsync(db.DocumentChunks, CancellationToken.None)));
    }

    [Fact]
    public async Task DocumentChunk_ForAnUnknownVersionOrConfiguration_IsRejectedByForeignKeys()
    {
        await using var sp = await MigratedAsync();
        var config = NewConfig(IndexConfigurationStatus.Active);
        var v = await AddVersionAsync(sp);
        await SaveAsync(sp, config);

        await Assert.ThrowsAnyAsync<Exception>(() => SaveAsync(sp, NewChunk(v, Guid.NewGuid(), 0)));
        await Assert.ThrowsAnyAsync<Exception>(() => SaveAsync(sp, NewChunk((v.Kb, v.Doc, Guid.NewGuid()), config.Id, 0)));
    }

    [Fact]
    public async Task RemoveChunksOfVersion_DeletesOnlyThatVersionAndConfig()
    {
        await using var sp = await MigratedAsync();
        var active = NewConfig(IndexConfigurationStatus.Active);
        var building = NewConfig(IndexConfigurationStatus.Building, "m2", 768);
        var v1 = await AddVersionAsync(sp);
        var v2 = await AddVersionAsync(sp);
        await SaveAsync(sp, active, building);
        await SaveAsync(sp, NewChunk(v1, active.Id, 0), NewChunk(v1, active.Id, 1), NewChunk(v1, building.Id, 0), NewChunk(v2, active.Id, 0));

        var removed = 0;
        await InScopeAsync(sp, async (db, _, _) => removed = await db.RemoveChunksOfVersionAsync(v1.Version, active.Id, CancellationToken.None));

        Assert.Equal(2, removed);
        await InScopeAsync(sp, async (db, query, _) =>
        {
            var left = await query.ToListAsync(db.DocumentChunks, CancellationToken.None);
            Assert.Equal(2, left.Count);
            Assert.Contains(left, c => c.VersionId == v1.Version && c.IndexConfigurationId == building.Id);
            Assert.Contains(left, c => c.VersionId == v2.Version && c.IndexConfigurationId == active.Id);
        });
    }

    [Fact]
    public async Task HardDeletingADocument_CascadesToItsChunks_ButNotToConfigurations()
    {
        await using var sp = await MigratedAsync();
        var config = NewConfig(IndexConfigurationStatus.Active);
        var v = await AddVersionAsync(sp);
        await SaveAsync(sp, config);
        await SaveAsync(sp, NewChunk(v, config.Id, 0));

        await InScopeAsync(sp, async (db, query, _) =>
        {
            var doc = (await query.FirstOrDefaultAsync(db.Documents.Where(d => d.Id == v.Doc), CancellationToken.None))!;
            db.Remove(doc);
            await db.SaveChangesAsync(CancellationToken.None);
        });

        await InScopeAsync(sp, async (db, query, _) =>
        {
            Assert.Equal(0, await query.CountAsync(db.DocumentChunks, CancellationToken.None));
            Assert.Equal(1, await query.CountAsync(db.IndexConfigurations, CancellationToken.None));
        });
    }

    private static IndexConfigurationService Service(IServiceProvider scope, InMemoryVectorStore vectors, OllamaOptions ollama) =>
        new(scope.GetRequiredService<IAppDbContext>(), scope.GetRequiredService<IAsyncQueryExecutor>(), vectors, ollama,
            new RagOptions(), new FakeDateTimeProvider(FixedNow), scope.GetRequiredService<IAuditLogger>());

    [Fact]
    public async Task EnsureActive_RunInParallel_LeavesExactlyOneActiveConfiguration()
    {
        await using var sp = await MigratedAsync();
        var vectors = new InMemoryVectorStore();
        var ollama = new OllamaOptions { EmbeddingModel = "bge-m3", EmbeddingDimensions = 1024 };

        var results = await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => Task.Run(async () =>
        {
            await using var scope = sp.CreateAsyncScope();
            return await Service(scope.ServiceProvider, vectors, ollama).EnsureActiveAsync(CancellationToken.None);
        })));

        Assert.Single(results.Select(r => r.Id).Distinct());
        await InScopeAsync(sp, async (db, query, _) =>
            Assert.Equal(1, await query.CountAsync(db.IndexConfigurations.Where(c => c.Status == IndexConfigurationStatus.Active), CancellationToken.None)));
    }

    [Fact]
    public async Task EnsureActive_WhenARivalInsertsTheActiveRowJustBeforeTheSave_UsesTheRivalsConfiguration()
    {
        await using var sp = await MigratedAsync();
        var vectors = new InMemoryVectorStore();
        var ollama = new OllamaOptions { EmbeddingModel = "bge-m3", EmbeddingDimensions = 1024 };
        var rival = NewConfig(IndexConfigurationStatus.Active);

        ActiveIndex loser;
        await using (var scope = sp.CreateAsyncScope())
        {
            // FindActive has already returned null when SaveChanges runs: the rival commits in between (deterministic race).
            var racing = new RivalInsertingDbContext(
                scope.ServiceProvider.GetRequiredService<IAppDbContext>(),
                () => SaveAsync(sp, rival));
            var service = new IndexConfigurationService(racing, scope.ServiceProvider.GetRequiredService<IAsyncQueryExecutor>(), vectors,
                ollama, new RagOptions(), new FakeDateTimeProvider(FixedNow), scope.ServiceProvider.GetRequiredService<IAuditLogger>());
            loser = await service.EnsureActiveAsync(CancellationToken.None);
        }

        Assert.Equal(rival.Id, loser.Id);
        Assert.Equal(rival.CollectionName, loser.Collection);
        ActiveIndex later = default!;
        await InScopeAsync(sp, async (_, _, scope) => later = await Service(scope, vectors, ollama).EnsureActiveAsync(CancellationToken.None));
        Assert.Equal(rival.Id, later.Id);
        await InScopeAsync(sp, async (db, query, _) =>
            Assert.Equal(1, await query.CountAsync(db.IndexConfigurations.Where(c => c.Status == IndexConfigurationStatus.Active), CancellationToken.None)));
    }

    /// <summary>Delegating context that runs a callback once, just before the first save (used to force a write race).</summary>
    private sealed class RivalInsertingDbContext(IAppDbContext inner, Func<Task> beforeFirstSave) : IAppDbContext
    {
        private bool _fired;

        public IQueryable<User> Users => inner.Users;
        public IQueryable<KnowledgeBase> KnowledgeBases => inner.KnowledgeBases;
        public IQueryable<RefreshToken> RefreshTokens => inner.RefreshTokens;
        public IQueryable<AuditLog> AuditLogs => inner.AuditLogs;
        public IQueryable<Document> Documents => inner.Documents;
        public IQueryable<Document> AllDocuments => inner.AllDocuments;
        public IQueryable<IndexConfiguration> IndexConfigurations => inner.IndexConfigurations;
        public IQueryable<DocumentChunk> DocumentChunks => inner.DocumentChunks;
        public IQueryable<KnowledgeBase> AllKnowledgeBases => inner.AllKnowledgeBases;
        public IQueryable<Conversation> Conversations => inner.Conversations;
        public IQueryable<ChatMessage> ChatMessages => inner.ChatMessages;

        public Task<int> RemoveConversationAsync(Guid conversationId, CancellationToken ct) => inner.RemoveConversationAsync(conversationId, ct);

        public Task<int> RemoveConversationsOfKnowledgeBaseAsync(Guid knowledgeBaseId, CancellationToken ct) =>
            inner.RemoveConversationsOfKnowledgeBaseAsync(knowledgeBaseId, ct);

        public Task<int> RemoveMessageSourcesOfDocumentAsync(Guid documentId, CancellationToken ct) => inner.RemoveMessageSourcesOfDocumentAsync(documentId, ct);

        public Task<int> RemoveChunksOfDocumentAsync(Guid documentId, CancellationToken ct) => inner.RemoveChunksOfDocumentAsync(documentId, ct);

        public Task<int> RemoveChunksOfVersionAsync(Guid versionId, Guid indexConfigurationId, CancellationToken ct) =>
            inner.RemoveChunksOfVersionAsync(versionId, indexConfigurationId, ct);

        public Task<T> RunSerializedAsync<T>(string lockKey, Func<CancellationToken, Task<T>> work, CancellationToken ct) =>
            inner.RunSerializedAsync(lockKey, work, ct);

        public void Add<T>(T entity) where T : class => inner.Add(entity);

        public void Remove<T>(T entity) where T : class => inner.Remove(entity);

        public void SetExpectedRowVersion(KnowledgeBase knowledgeBase, byte[] rowVersion) => inner.SetExpectedRowVersion(knowledgeBase, rowVersion);

        public void SetExpectedRowVersion(Document document, byte[] rowVersion) => inner.SetExpectedRowVersion(document, rowVersion);

        public async Task<int> SaveChangesAsync(CancellationToken cancellationToken)
        {
            if (!_fired)
            {
                _fired = true;
                await beforeFirstSave();
            }

            return await inner.SaveChangesAsync(cancellationToken);
        }
    }

    [Fact]
    public async Task Activate_OnRealSql_SwitchesTheActiveConfiguration_InOneSave()
    {
        await using var sp = await MigratedAsync();
        var vectors = new InMemoryVectorStore();
        var ollama = new OllamaOptions { EmbeddingModel = "bge-m3", EmbeddingDimensions = 1024 };
        Guid oldId = default, newId = default;
        await InScopeAsync(sp, async (_, _, scope) => oldId = (await Service(scope, vectors, ollama).EnsureActiveAsync(CancellationToken.None)).Id);
        ollama.EmbeddingModel = "nomic-embed-text";
        ollama.EmbeddingDimensions = 768;
        await InScopeAsync(sp, async (_, _, scope) => newId = (await Service(scope, vectors, ollama).BeginRebuildAsync(CancellationToken.None)).Id);

        await InScopeAsync(sp, async (_, _, scope) => await Service(scope, vectors, ollama).ActivateAsync(newId, CancellationToken.None));

        await InScopeAsync(sp, async (db, query, scope) =>
        {
            var configs = (await query.ToListAsync(db.IndexConfigurations, CancellationToken.None)).ToDictionary(c => c.Id);
            Assert.Equal(IndexConfigurationStatus.Retired, configs[oldId].Status);
            Assert.Equal(IndexConfigurationStatus.Active, configs[newId].Status);
            Assert.Equal("nomic-embed-text", (await Service(scope, vectors, ollama).GetActiveAsync(CancellationToken.None)).EmbeddingModel);
        });
    }
}
