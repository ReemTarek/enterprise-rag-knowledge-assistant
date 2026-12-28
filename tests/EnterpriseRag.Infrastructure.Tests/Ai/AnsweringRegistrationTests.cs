using EnterpriseRag.Application;
using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Answers;
using EnterpriseRag.Application.Indexing;
using EnterpriseRag.Infrastructure.Ai;
using EnterpriseRag.Infrastructure.Tests.Persistence;
using EnterpriseRag.Infrastructure.VectorStore;
using EnterpriseRag.Shared.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace EnterpriseRag.Infrastructure.Tests.Ai;

/// <summary>
/// The composition Task 9 gives the API host (persistence + Ollama + Qdrant + the answering services) builds with scope and
/// build validation, so adding the stores to the API cannot leave a handler unresolvable. Nothing connects at build time.
/// </summary>
public sealed class AnsweringRegistrationTests
{
    [Fact]
    public async Task AddAnswering_WithTheAiAndVectorStoreAdapters_ResolvesTheAnswerHandlerAndIndexConfiguration()
    {
        var settings = InfrastructureHarness.BaseSettings(ApiFakeConnection);
        settings["Storage:Provider"] = "Local";
        settings["Ai:Ollama:EmbeddingModel"] = "bge-m3";
        settings["Ai:Ollama:EmbeddingDimensions"] = "1024";
        settings["Ai:Ollama:ChatModel"] = "qwen3:8b";
        settings["Storage:Local:RootPath"] = Path.Combine(Path.GetTempPath(), "rag-reg-test");
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddInfrastructure(configuration);
        services.AddApplication();
        services.AddDocumentStorage(configuration);
        services.AddOllamaAi(configuration);
        services.AddQdrantVectorStore(configuration);
        services.AddValidatedOptions<RagOptions>(configuration, "Rag");
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<RagOptions>>().Value);
        services.AddScoped<ICurrentUserService>(_ => new FakeCurrentUser("00000000-0000-0000-0000-000000000001"));
        services.AddSingleton<IDateTimeProvider>(new SystemClockStub());
        services.AddAnswering();

        await using var provider = services.BuildServiceProvider(new ServiceProviderOptions { ValidateScopes = true, ValidateOnBuild = true });
        await using var scope = provider.CreateAsyncScope();

        Assert.NotNull(scope.ServiceProvider.GetRequiredService<AnswerQuestionHandler>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<RetrievalService>());
        Assert.NotNull(scope.ServiceProvider.GetRequiredService<IndexConfigurationService>());
    }

    [Fact]
    public async Task AddApplication_AloneNeverRegistersWorkerOnlyOrStoreDependentServices()
    {
        var services = new ServiceCollection();
        services.AddApplication();

        await Task.CompletedTask;
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IndexConfigurationService));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(IndexDocumentVersionHandler));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(RebuildIndexHandler));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(ReconcileVectorsHandler));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(EnterpriseRag.Application.Documents.PurgeDeletedDocumentsHandler));
        Assert.DoesNotContain(services, d => d.ServiceType == typeof(AnswerQuestionHandler));
    }

    private const string ApiFakeConnection = "Server=localhost,1;Database=Fake;User Id=x;Password=x;Connect Timeout=2;TrustServerCertificate=True";

    private sealed class SystemClockStub : IDateTimeProvider
    {
        public DateTime UtcNow => DateTime.UtcNow;
    }

    private sealed class FakeCurrentUser(string id) : ICurrentUserService
    {
        public string? UserId => id;

        public Guid? UserGuid => Guid.Parse(id);

        public bool IsAdmin => false;
    }
}
