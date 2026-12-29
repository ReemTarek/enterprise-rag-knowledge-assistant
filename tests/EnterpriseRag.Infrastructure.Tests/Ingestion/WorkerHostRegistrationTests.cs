using EnterpriseRag.Application.Documents;
using EnterpriseRag.Application.Indexing;
using EnterpriseRag.Infrastructure.Tests.Persistence;
using EnterpriseRag.Worker;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace EnterpriseRag.Infrastructure.Tests.Ingestion;

/// <summary>
/// The Worker host's real registrations (<c>AddDocumentPurge</c> + <c>AddIngestion</c>, i.e. persistence, storage, extraction, Ollama,
/// Qdrant, <c>AddIndexing</c>; NOT <c>AddApplication</c>: its auth and user handlers need the API-only password hasher and token service,
/// so the Worker would have failed container validation in Development) build with scope validation and validate-on-build, like the API host test does
/// for the API: a handler or hosted service whose dependency the Worker does not register fails HERE, not when the container starts.
/// Nothing connects at build time (SQL, Ollama and Qdrant addresses are unreachable on purpose).
/// </summary>
public sealed class WorkerHostRegistrationTests
{
    [Fact]
    public async Task WorkerHost_BuildsWithScopeAndBuildValidation_AndResolvesEveryIndexingHandlerAndHostedService()
    {
        var settings = InfrastructureHarness.BaseSettings("Server=localhost,1;Database=Fake;User Id=x;Password=x;Connect Timeout=2;TrustServerCertificate=True");
        settings["Storage:Provider"] = "Local";
        settings["Storage:Local:RootPath"] = Path.Combine(Path.GetTempPath(), "rag-worker-reg-test");
        settings["Ai:Ollama:EmbeddingModel"] = "bge-m3";
        settings["Ai:Ollama:EmbeddingDimensions"] = "1024";
        settings["Ai:Ollama:ChatModel"] = "qwen3:8b";
        settings["Ai:Ollama:BaseUrl"] = "http://127.0.0.1:1";
        settings["Qdrant:BaseUrl"] = "http://127.0.0.1:1";
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDocumentPurge(configuration);
        services.AddIngestion(configuration);

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        await using var scope = provider.CreateAsyncScope();

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IndexDocumentVersionHandler>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<RebuildIndexHandler>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<ReconcileVectorsHandler>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<PurgeDeletedDocumentsHandler>());
        var hosted = provider.GetServices<IHostedService>().Select(h => h.GetType()).ToList();
        Assert.Contains(typeof(IngestionService), hosted);
        Assert.Contains(typeof(DocumentPurgeService), hosted);
    }
}
