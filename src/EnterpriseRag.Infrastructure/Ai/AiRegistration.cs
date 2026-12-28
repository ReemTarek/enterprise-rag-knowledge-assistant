using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Shared.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace EnterpriseRag.Infrastructure.Ai;

public static class AiRegistration
{
    /// <summary>
    /// Registers the Ollama embedding and chat adapters (singletons, one pooled <see cref="HttpClient"/>) and the
    /// <c>dependencies</c>-tagged health check. Options come from the <c>Ai</c> section. Called by the API and Worker hosts.
    /// </summary>
    public static IServiceCollection AddOllamaAi(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddValidatedOptions<AiOptions>(configuration, "Ai");
        services.AddSingleton(sp =>
        {
            var ollama = sp.GetRequiredService<IOptions<AiOptions>>().Value.Ollama;
            WarnAboutRiskyConfiguration(ollama, sp.GetRequiredService<ILogger<OllamaOptions>>());
            return ollama;
        });
        services.AddSingleton(sp =>
        {
            var ollama = sp.GetRequiredService<OllamaOptions>();
            // Per-attempt timeouts are applied by OllamaHttpClient so a timeout can be told apart from a caller cancel.
            var http = new HttpClient(new SocketsHttpHandler { PooledConnectionLifetime = TimeSpan.FromMinutes(5) })
            {
                BaseAddress = new Uri(ollama.BaseUrl.TrimEnd('/') + "/"),
                Timeout = Timeout.InfiniteTimeSpan,
            };
            return new OllamaHttpClient(http, ollama, sp.GetRequiredService<ILogger<OllamaHttpClient>>());
        });
        services.AddSingleton<IEmbeddingService, OllamaEmbeddingService>();
        services.AddSingleton<IChatCompletionService, OllamaChatCompletionService>();
        services.AddSingleton<OllamaHealthCheck>();
        services.AddHealthChecks().AddCheck<OllamaHealthCheck>("ollama", HealthStatus.Unhealthy, ["dependencies"], TimeSpan.FromSeconds(5));
        return services;
    }

    /// <summary>A <c>NumCtx</c> above the measured-safe value is allowed but warned about: the models may evict each other on an 8 GB GPU.</summary>
    public static void WarnAboutRiskyConfiguration(OllamaOptions options, ILogger logger)
    {
        if (options.NumCtxMayEvictModelsOnSmallGpu)
        {
            logger.LogWarning(
                "Ai:Ollama:NumCtx is {NumCtx}, above {Safe}: on an 8 GB GPU the embedding and chat models may evict each other on every call (measured 11-15 s per call). See docs/INFRASTRUCTURE.md",
                options.NumCtx, OllamaOptions.MaxNumCtxForEightGbGpu);
        }
    }
}
