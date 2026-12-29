using System.Net.Http.Headers;
using System.Text;
using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Indexing;
using EnterpriseRag.Application.Rag;
using EnterpriseRag.Application.Tests.Fakes;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Shared.Options;
using Microsoft.Extensions.DependencyInjection;
using Serilog.Core;
using Serilog.Events;
using static EnterpriseRag.API.IntegrationTests.Support.DocumentApi;
using static EnterpriseRag.API.IntegrationTests.Support.KnowledgeBaseApi;

namespace EnterpriseRag.API.IntegrationTests.Support;

/// <summary>Every Serilog event of the host, rendered with its properties and exception, for "this text never reaches a log" assertions.</summary>
public sealed class CapturedLogs : ILogEventSink
{
    private readonly List<string> _lines = [];

    public void Emit(LogEvent logEvent)
    {
        var text = new StringBuilder(logEvent.RenderMessage());
        foreach (var property in logEvent.Properties)
        {
            text.Append(' ').Append(property.Key).Append('=').Append(property.Value);
        }

        if (logEvent.Exception is not null)
        {
            text.Append(' ').Append(logEvent.Exception);
        }

        lock (_lines)
        {
            _lines.Add(text.ToString());
        }
    }

    public IReadOnlyList<string> Lines
    {
        get
        {
            lock (_lines)
            {
                return _lines.ToList();
            }
        }
    }

    public void Clear()
    {
        lock (_lines)
        {
            _lines.Clear();
        }
    }
}

/// <summary>Vector store wrapper that can be switched to "Qdrant is down".</summary>
public sealed class SwitchableVectorStore(IVectorStore inner) : IVectorStore
{
    public Exception? FailWith { get; set; }

    private void Check()
    {
        if (FailWith is not null)
        {
            throw FailWith;
        }
    }

    public Task EnsureCollectionAsync(string collection, int dimensions, CancellationToken ct) { Check(); return inner.EnsureCollectionAsync(collection, dimensions, ct); }

    public Task<VectorCollectionInfo?> GetCollectionAsync(string collection, CancellationToken ct) { Check(); return inner.GetCollectionAsync(collection, ct); }

    public Task UpsertAsync(string collection, IReadOnlyList<VectorPoint> points, CancellationToken ct) { Check(); return inner.UpsertAsync(collection, points, ct); }

    public Task<IReadOnlyList<VectorHit>> SearchAsync(string collection, float[] vector, VectorSearchFilter filter, int limit, float scoreThreshold, CancellationToken ct) { Check(); return inner.SearchAsync(collection, vector, filter, limit, scoreThreshold, ct); }

    public Task SetActiveAsync(string collection, Guid versionId, bool isActive, CancellationToken ct) { Check(); return inner.SetActiveAsync(collection, versionId, isActive, ct); }

    public Task<long> CountByVersionAsync(string collection, Guid versionId, CancellationToken ct) { Check(); return inner.CountByVersionAsync(collection, versionId, ct); }

    public Task DeleteByVersionAsync(string collection, Guid versionId, CancellationToken ct) { Check(); return inner.DeleteByVersionAsync(collection, versionId, ct); }

    public Task DeleteByDocumentAsync(string collection, Guid documentId, CancellationToken ct) { Check(); return inner.DeleteByDocumentAsync(collection, documentId, ct); }

    public Task DeleteCollectionAsync(string collection, CancellationToken ct) { Check(); return inner.DeleteCollectionAsync(collection, ct); }
}

/// <summary>Reads a stored .txt as UTF-8: the Worker's real extractors are not part of the API host.</summary>
public sealed class Utf8TextProcessor : IDocumentProcessor
{
    public async Task<ExtractedDocument> ExtractAsync(Stream content, DetectedFileType type, CancellationToken ct)
    {
        using var reader = new StreamReader(content, Encoding.UTF8);
        return new ExtractedDocument([new ExtractedSection(await reader.ReadToEndAsync(ct), null, null)]);
    }
}

/// <summary>
/// The real API pipeline over real SQL with fake Ollama (embedding and chat) and an in-memory vector store. Documents are uploaded
/// through the API and then indexed with the real <see cref="IndexDocumentVersionHandler"/> (what the Worker does), so retrieval
/// runs against genuine SQL rows and chunk metadata.
/// </summary>
public sealed class AnswerWorld : IAsyncDisposable
{
    public const string Model = "fake-embedding";
    public const int Dimensions = 512; // few hash collisions between unrelated words

    public FakeEmbeddingService Embeddings { get; } = new(Dimensions, Model);

    public ScriptedChatService Chat { get; } = new();

    public InMemoryVectorStore Store { get; } = new();

    public SwitchableVectorStore Vectors { get; }

    public CapturedLogs Logs { get; } = new();

    public ApiFactory Factory { get; }

    public HttpClient Client { get; }

    private AnswerWorld(ApiDatabaseFixture db, IReadOnlyDictionary<string, string?>? settings, string model)
    {
        Vectors = new SwitchableVectorStore(Store);
        var merged = new Dictionary<string, string?>
        {
            ["Ai:Ollama:EmbeddingModel"] = model,
            ["Ai:Ollama:EmbeddingDimensions"] = Dimensions.ToString(),
            ["Rag:ScoreThreshold"] = "0.2",
            // Every level and every category: the appsettings overrides (Microsoft.AspNetCore etc. at Warning) would otherwise hide Trace/Debug records.
            ["Serilog:MinimumLevel:Default"] = "Verbose",
            ["Serilog:MinimumLevel:Override:Microsoft.AspNetCore"] = "Verbose",
            ["Serilog:MinimumLevel:Override:Microsoft.EntityFrameworkCore"] = "Verbose",
            ["Serilog:MinimumLevel:Override:System"] = "Verbose",
            ["Serilog:MinimumLevel:Override:Microsoft"] = "Verbose",
            // One long window: a count-based assertion must never straddle a window boundary (the old flake).
            ["RateLimit:WindowSeconds"] = "3600",
        };
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            merged[key] = value;
        }

        Factory = db.CreateFactory(merged, services =>
        {
            services.AddSingleton<IEmbeddingService>(Embeddings);
            services.AddSingleton<IChatCompletionService>(Chat);
            services.AddSingleton<IVectorStore>(Vectors);
            services.AddSingleton<ILogEventSink>(Logs);
        });
        Client = AuthHttp.CreateClient(Factory);
    }

    public static AnswerWorld Create(ApiDatabaseFixture db, IReadOnlyDictionary<string, string?>? settings = null, string model = Model) =>
        new(db, settings, model);

    /// <summary>Uploads a UTF-8 text document through the API and indexes it the way the Worker does. Returns (document id, version id).</summary>
    public async Task<(Guid Document, Guid Version)> AddDocumentAsync(string token, Guid kb, string title, string fileName, string text)
    {
        var uploaded = await UploadOkAsync(Client, token, kb, Encoding.UTF8.GetBytes(text), fileName, title);
        await IndexAsync(kb, uploaded.Id, uploaded.VersionId);
        return (uploaded.Id, uploaded.VersionId);
    }

    public async Task IndexAsync(Guid kb, Guid documentId, Guid versionId)
    {
        await using var scope = Factory.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<IAppDbContext>();
        var query = sp.GetRequiredService<IAsyncQueryExecutor>();
        var indexes = sp.GetRequiredService<IndexConfigurationService>();
        await indexes.EnsureActiveAsync(CancellationToken.None);
        var document = await query.FirstOrDefaultAsync(db.Documents.Where(d => d.Id == documentId), CancellationToken.None)
            ?? throw new InvalidOperationException("document not found");
        document.StartProcessing(versionId, DateTime.UtcNow);
        await db.SaveChangesAsync(CancellationToken.None);
        var attempts = document.Versions.Single(v => v.Id == versionId).ProcessingAttempts;
        var handler = new IndexDocumentVersionHandler(
            db, query, indexes, new Utf8TextProcessor(), Embeddings, Vectors, sp.GetRequiredService<IFileStorageService>(),
            sp.GetRequiredService<RagOptions>(), new IngestionOptions { BatchSize = 8 }, sp.GetRequiredService<IDateTimeProvider>(),
            sp.GetRequiredService<IAuditLogger>());
        var outcome = await handler.HandleAsync(new IngestionJob(kb, documentId, versionId, attempts), CancellationToken.None);
        Assert.Equal(IndexOutcomeKind.Indexed, outcome.Kind);
    }

    public string AnswerUrl(Guid kb) => $"{Root}/{kb}/answer";

    public Task<HttpResponseMessage> AskAsync(string? token, Guid kb, string question) =>
        SendAsync(Client, HttpMethod.Post, AnswerUrl(kb), token, new { question });

    public Task<HttpResponseMessage> AskRawAsync(string? token, Guid kb, string rawJson, string contentType = "application/json")
    {
        var request = new HttpRequestMessage(HttpMethod.Post, AnswerUrl(kb)) { Content = new StringContent(rawJson, Encoding.UTF8, contentType) };
        if (token is not null)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        }

        return Client.SendAsync(request);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        await Factory.DisposeAsync();
    }
}
