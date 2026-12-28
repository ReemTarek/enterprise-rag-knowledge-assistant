using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Documents;
using EnterpriseRag.Application;
using EnterpriseRag.Infrastructure;
using EnterpriseRag.Infrastructure.Ai;
using EnterpriseRag.Infrastructure.VectorStore;
using EnterpriseRag.Shared.Options;
using Microsoft.Extensions.Options;

namespace EnterpriseRag.Worker;

public static class WorkerRegistration
{
    /// <summary>
    /// Everything the purge job needs and nothing the API owns: persistence, document storage, the purge handler and
    /// the hosted service. Deliberately no Jwt, Seed or identity registrations.
    /// </summary>
    public static IServiceCollection AddDocumentPurge(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddSingleton<ICurrentUserService, SystemCurrentUser>();
        services.AddPersistence(configuration);
        services.AddDocumentStorage(configuration);
        services.AddQdrantVectorStore(configuration); // the purge removes vectors too (never contacted at startup)
        services.AddScoped<PurgeDeletedDocumentsHandler>();
        services.AddSingleton<EnterpriseRag.Infrastructure.Storage.SpoolFileSweeper>();
        services.AddSingleton<DocumentPurgeService>();
        services.AddHostedService(sp => sp.GetRequiredService<DocumentPurgeService>());
        return services;
    }

    /// <summary>
    /// The indexing pipeline: text extraction, the Ollama embedding adapter, the Qdrant vector store, the SQL queue, the
    /// Application handlers and the loop. Call after <see cref="AddDocumentPurge"/> (persistence, document storage and the vector store are
    /// registered there, once). The loop needs Ollama and Qdrant only when it claims work: neither is contacted at startup,
    /// and the Worker stays healthy while they are down.
    /// </summary>
    public static IServiceCollection AddIngestion(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddDocumentExtraction(configuration);
        services.AddOllamaAi(configuration);
        services.AddValidatedOptions<RagOptions>(configuration, "Rag");
        // Cross-option rule: the stale-sweep timeout must exceed extraction plus one embedding batch (runs at startup).
        services.AddSingleton<Microsoft.Extensions.Options.IValidateOptions<IngestionOptions>, IngestionTimingValidator>();
        services.AddSingleton(sp => sp.GetRequiredService<IOptions<RagOptions>>().Value);
        services.AddApplication();
        services.AddIndexing();
        services.AddSingleton<IngestionService>();
        services.AddHostedService(sp => sp.GetRequiredService<IngestionService>());
        return services;
    }
}

/// <summary>The Worker acts as the system: no user id, no roles (audit entries and updates record a null actor).</summary>
public sealed class SystemCurrentUser : ICurrentUserService
{
    public string? UserId => null;

    public Guid? UserGuid => null;

    public bool IsAdmin => false;
}
