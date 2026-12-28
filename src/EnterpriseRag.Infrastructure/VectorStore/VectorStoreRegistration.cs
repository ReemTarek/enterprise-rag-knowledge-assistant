using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Shared.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EnterpriseRag.Infrastructure.VectorStore;

public static class VectorStoreRegistration
{
    /// <summary>
    /// Registers <see cref="QdrantVectorStore"/> as the singleton <see cref="IVectorStore"/> (one pooled <see cref="HttpClient"/>);
    /// options come from the <c>Qdrant</c> section and are validated at startup. Called by the API and Worker hosts in later tasks.
    /// </summary>
    public static IServiceCollection AddQdrantVectorStore(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddValidatedOptions<QdrantOptions>(configuration, QdrantOptions.SectionName);
        services.AddSingleton<IVectorStore>(sp =>
        {
            var qdrant = sp.GetRequiredService<IOptions<QdrantOptions>>().Value;
            // Per-request timeouts are applied by the adapter so a timeout can be told apart from a caller cancel.
            var http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
            {
                BaseAddress = new Uri(qdrant.BaseUrl.TrimEnd('/') + "/"),
                Timeout = Timeout.InfiniteTimeSpan,
            };
            return new QdrantVectorStore(http, qdrant, sp.GetRequiredService<ILogger<QdrantVectorStore>>());
        });
        services.AddSingleton<VectorStoreHealthCheck>();
        services.AddHealthChecks().AddCheck<VectorStoreHealthCheck>("qdrant", HealthStatus.Unhealthy, ["dependencies"], TimeSpan.FromSeconds(5));
        return services;
    }
}
