using EnterpriseRag.Application;
using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Answers;
using EnterpriseRag.Application.Documents;
using EnterpriseRag.Application.Indexing;
using EnterpriseRag.Application.KnowledgeBases;
using EnterpriseRag.Domain.Identity;
using EnterpriseRag.Domain.KnowledgeBases;
using EnterpriseRag.Infrastructure.Ai;
using EnterpriseRag.Infrastructure.Persistence;
using EnterpriseRag.Infrastructure.VectorStore;
using EnterpriseRag.Shared.Options;
using EnterpriseRag.Infrastructure.Tests.Persistence;
using EnterpriseRag.Infrastructure.Tests.VectorStore;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace EnterpriseRag.Infrastructure.Tests.Evaluation;

/// <summary>One throwaway SQL Server and one throwaway Qdrant (both Testcontainers) for the access matrix and the evaluation.</summary>
public sealed class RagInfraFixture : IAsyncLifetime
{
    private readonly SqlServerFixture _sql = new();
    private readonly QdrantFixture _qdrant = new();

    public Uri QdrantUri => _qdrant.BaseUri;

    public string NewDatabaseConnectionString() => _sql.NewDatabaseConnectionString();

    public Task InitializeAsync() => Task.WhenAll(_sql.InitializeAsync(), _qdrant.InitializeAsync());

    public Task DisposeAsync() => Task.WhenAll(_sql.DisposeAsync(), _qdrant.DisposeAsync());
}

[CollectionDefinition(Name)]
public sealed class RagInfraCollection : ICollectionFixture<RagInfraFixture>
{
    public const string Name = "RagInfra";
}

/// <summary>The caller of the next operation. The stack runs one operation at a time, so one mutable holder is enough.</summary>
public sealed class MutableCurrentUser : ICurrentUserService
{
    public Guid? Id { get; set; }

    public bool Admin { get; set; }

    public string? UserId => Id?.ToString();

    public Guid? UserGuid => Id;

    public bool IsAdmin => Admin;
}

/// <summary>
/// The real composition (SQL persistence, local file storage, the real extractors, the Application handlers, the SQL ingestion queue,
/// the Qdrant adapter) with a test database and a test Qdrant. The embedding and chat services are the caller's choice: fakes for the
/// access matrix, the real Ollama adapters for the evaluation. Operations run as a given user through the same handlers the API calls.
/// </summary>
public sealed class RagStack : IAsyncDisposable
{
    private readonly MutableCurrentUser _holder;
    private readonly string _storageRoot;
    private readonly bool _ownsStorage;

    private RagStack(ServiceProvider services, MutableCurrentUser holder, string storageRoot, bool ownsStorage)
    {
        _ownsStorage = ownsStorage;
        Services = services;
        _holder = holder;
        _storageRoot = storageRoot;
    }

    public ServiceProvider Services { get; }

    /// <summary>Lets a second stack (another model, other options) reuse this one's database, files and Qdrant.</summary>
    public IDictionary<string, string?> Shared => new Dictionary<string, string?>
    {
        ["Database:ConnectionString"] = Services.GetRequiredService<IConfiguration>()["Database:ConnectionString"],
        ["Storage:Local:RootPath"] = _storageRoot,
    };

    /// <param name="settings">Overrides on top of the defaults (Ollama and Rag options).</param>
    /// <param name="configure">Runs last: replace the embedding or chat service, wrap the vector store, add log providers.</param>
    public static async Task<RagStack> CreateAsync(
        RagInfraFixture infra, IDictionary<string, string?>? settings = null, Action<IServiceCollection>? configure = null)
    {
        var ownsStorage = settings is null || !settings.ContainsKey("Storage:Local:RootPath");
        var storageRoot = ownsStorage ? Path.Combine(Path.GetTempPath(), "rag-stack-" + Guid.NewGuid().ToString("N")) : settings!["Storage:Local:RootPath"]!;
        var holder = new MutableCurrentUser();
        var merged = InfrastructureHarness.BaseSettings(infra.NewDatabaseConnectionString());
        merged["Storage:Provider"] = "Local";
        merged["Storage:Local:RootPath"] = storageRoot;
        merged["Ai:Ollama:EmbeddingModel"] = "fake-embedding";
        merged["Ai:Ollama:EmbeddingDimensions"] = "512";
        merged["Ai:Ollama:ChatModel"] = "qwen3:8b";
        merged["Qdrant:BaseUrl"] = infra.QdrantUri.ToString().TrimEnd('/');
        merged["Rag:ScoreThreshold"] = "0.2";
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            merged[key] = value;
        }

        var configuration = new ConfigurationBuilder().AddInMemoryCollection(merged).Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(configuration);
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddInfrastructure(configuration);
        services.AddApplication();
        services.AddDocumentStorage(configuration);
        services.AddDocumentExtraction(configuration);
        services.AddOllamaAi(configuration);
        services.AddQdrantVectorStore(configuration);
        services.AddValidatedOptions<EnterpriseRag.Shared.Options.RagOptions>(configuration, "Rag");
        services.AddSingleton(sp => sp.GetRequiredService<Microsoft.Extensions.Options.IOptions<EnterpriseRag.Shared.Options.RagOptions>>().Value);
        services.AddIndexing();
        services.AddAnswering();
        services.AddSingleton<IDateTimeProvider, SystemClock>();
        services.AddSingleton<ICurrentUserService>(holder);
        configure?.Invoke(services);

        var stack = new RagStack(services.BuildServiceProvider(validateScopes: true), holder, storageRoot, ownsStorage);
        await using (var scope = stack.Services.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.MigrateAsync();
        }

        return stack;
    }

    private sealed class SystemClock : IDateTimeProvider
    {
        public DateTime UtcNow => DateTime.UtcNow;
    }

    /// <summary>Runs <paramref name="action"/> in a fresh scope as the given user (null = nobody, admin = global admin without memberships).</summary>
    public async Task<T> AsAsync<T>(Guid? user, Func<IServiceProvider, Task<T>> action, bool admin = false)
    {
        _holder.Id = user;
        _holder.Admin = admin;
        await using var scope = Services.CreateAsyncScope();
        return await action(scope.ServiceProvider);
    }

    public async Task<Guid> CreateUserAsync(string name, GlobalRole role = GlobalRole.User)
    {
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var user = User.Create($"{name}-{Guid.NewGuid():N}@example.com", name, "hash", role, mustChangePassword: false);
        db.Add(user);
        await db.SaveChangesAsync();
        return user.Id;
    }

    public Task<Guid> CreateKnowledgeBaseAsync(Guid owner, string name) =>
        AsAsync(owner, async sp => (await sp.GetRequiredService<CreateKnowledgeBaseHandler>().HandleAsync(new CreateKnowledgeBaseCommand(name, null), CancellationToken.None)).Id);

    public Task AddMemberAsync(Guid owner, Guid kb, Guid user, KnowledgeBaseRole role) =>
        AsAsync(owner, async sp => await sp.GetRequiredService<AddMemberHandler>().HandleAsync(new AddMemberCommand(kb, user, role), CancellationToken.None));

    public Task RemoveMemberAsync(Guid owner, Guid kb, Guid user) =>
        AsAsync(owner, async sp =>
        {
            await sp.GetRequiredService<RemoveMemberHandler>().HandleAsync(new RemoveMemberCommand(kb, user), CancellationToken.None);
            return 0;
        });

    public Task DeleteKnowledgeBaseAsync(Guid owner, Guid kb) =>
        AsAsync(owner, async sp =>
        {
            await sp.GetRequiredService<DeleteKnowledgeBaseHandler>().HandleAsync(new DeleteKnowledgeBaseCommand(kb), CancellationToken.None);
            return 0;
        });

    public Task DeleteDocumentAsync(Guid owner, Guid kb, Guid document) =>
        AsAsync(owner, async sp =>
        {
            await sp.GetRequiredService<DeleteDocumentHandler>().HandleAsync(new DeleteDocumentCommand(kb, document), CancellationToken.None);
            return 0;
        });

    /// <summary>Uploads through the real <see cref="UploadDocumentHandler"/> (file inspection, storage, SQL rows). Returns (document id, version id).</summary>
    public async Task<(Guid Document, Guid Version)> UploadAsync(Guid user, Guid kb, string fileName, byte[] bytes, string? title = null)
    {
        var dto = await AsAsync(user, sp => sp.GetRequiredService<UploadDocumentHandler>()
            .HandleAsync(new UploadDocumentCommand(kb, fileName, new MemoryStream(bytes), title), CancellationToken.None));
        return (dto.Id, await LatestVersionAsync(dto.Id));
    }

    public async Task<(Guid Document, Guid Version)> ReplaceAsync(Guid user, Guid kb, Guid document, string fileName, byte[] bytes)
    {
        await AsAsync(user, sp => sp.GetRequiredService<ReplaceDocumentVersionHandler>()
            .HandleAsync(new ReplaceDocumentVersionCommand(kb, document, fileName, new MemoryStream(bytes)), CancellationToken.None));
        return (document, await LatestVersionAsync(document));
    }

    private async Task<Guid> LatestVersionAsync(Guid document)
    {
        await using var scope = Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return await db.DocumentVersions.AsNoTracking().Where(v => v.DocumentId == document).OrderByDescending(v => v.VersionNumber).Select(v => v.Id).FirstAsync();
    }

    /// <summary>
    /// What the Worker's loop does for every claimed version: <c>IIngestionQueue.ClaimNextAsync</c>, then the real
    /// <see cref="IndexDocumentVersionHandler"/> (extraction, chunking, embedding, upsert, activation). Returns the outcomes, one per version.
    /// </summary>
    public async Task<IReadOnlyList<IndexOutcome>> IndexPendingAsync()
    {
        var outcomes = new List<IndexOutcome>();
        await using var scope = Services.CreateAsyncScope();
        await scope.ServiceProvider.GetRequiredService<IndexConfigurationService>().EnsureActiveAsync(CancellationToken.None);
        var queue = scope.ServiceProvider.GetRequiredService<IIngestionQueue>();
        var handler = scope.ServiceProvider.GetRequiredService<IndexDocumentVersionHandler>();
        while (await queue.ClaimNextAsync(DateTime.UtcNow, CancellationToken.None) is { } job)
        {
            outcomes.Add(await handler.HandleAsync(job, CancellationToken.None));
        }

        return outcomes;
    }

    public Task<AnswerDto> AskAsync(Guid? user, Guid kb, string question, bool admin = false) =>
        AsAsync(user, sp => sp.GetRequiredService<AnswerQuestionHandler>().HandleAsync(new AnswerQuestionCommand(kb, question), CancellationToken.None), admin);

    public Task<IReadOnlyList<RetrievedChunk>> RetrieveAsync(Guid? user, Guid kb, string question, bool admin = false) =>
        AsAsync(user, sp => sp.GetRequiredService<RetrievalService>().RetrieveAsync(kb, question, CancellationToken.None), admin);

    public async ValueTask DisposeAsync()
    {
        await Services.DisposeAsync();
        if (_ownsStorage && Directory.Exists(_storageRoot))
        {
            Directory.Delete(_storageRoot, recursive: true);
        }
    }
}
