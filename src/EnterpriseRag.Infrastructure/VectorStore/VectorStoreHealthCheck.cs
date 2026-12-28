using EnterpriseRag.Application.Abstractions;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace EnterpriseRag.Infrastructure.VectorStore;

/// <summary>
/// Reachability of the vector store, through the port (so any <see cref="IVectorStore"/> can be probed): asks for a collection that
/// does not exist. "Not found" is a healthy answer (the store responded); an outage or timeout is unhealthy with the stable code
/// <see cref="HealthCodes.VectorStoreUnavailable"/> and nothing else (no description of the failure, no exception). Tag
/// <c>dependencies</c> only: <c>/health/ready</c> never depends on it.
/// </summary>
public sealed class VectorStoreHealthCheck(IVectorStore store) : IHealthCheck
{
    public const string ProbeCollection = "rag_health_probe";

    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        try
        {
            _ = await store.GetCollectionAsync(ProbeCollection, cancellationToken);
            return Result(HealthStatus.Healthy, "Vector store is reachable.", HealthCodes.Ok);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return Result(HealthStatus.Unhealthy, "Vector store is not reachable.", HealthCodes.VectorStoreUnavailable);
        }
    }

    private static HealthCheckResult Result(HealthStatus status, string description, string code) =>
        new(status, description, data: new Dictionary<string, object> { [HealthCodes.Key] = code });
}
