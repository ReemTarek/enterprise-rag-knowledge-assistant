using EnterpriseRag.Shared.Options;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace EnterpriseRag.Infrastructure.Ai;

/// <summary>
/// Unhealthy when Ollama is unreachable or the configured chat or embedding model is not pulled. Registered with the
/// <c>dependencies</c> tag only, so <c>/health/ready</c> stays up when Ollama is down.
/// </summary>
public sealed class OllamaHealthCheck(OllamaHttpClient client, OllamaOptions options) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        IReadOnlyList<string> pulled;
        try
        {
            pulled = await client.GetModelNamesAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return HealthCheckResult.Unhealthy("Ollama is not reachable.");
        }

        var missing = new[] { options.EmbeddingModel, options.ChatModel }
            .Where(model => !pulled.Contains(Normalize(model), StringComparer.OrdinalIgnoreCase))
            .ToList();
        return missing.Count == 0
            ? HealthCheckResult.Healthy("Ollama is reachable and both models are pulled.")
            : HealthCheckResult.Unhealthy("Ollama model not pulled: " + string.Join(", ", missing));
    }

    private static string Normalize(string model) => model.Contains(':') ? model : model + ":latest";
}
