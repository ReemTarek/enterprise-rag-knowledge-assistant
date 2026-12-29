using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace EnterpriseRag.API.Health;

/// <summary>
/// Runs the checks tagged <c>dependencies</c> (Ollama, Qdrant) for the admin-only <c>GET /api/admin/dependencies</c> endpoint. Every probe
/// makes outbound calls, so the report is cached for <c>Health:DependenciesCacheSeconds</c> (default 5): repeated calls cannot turn
/// the endpoint into a request amplifier against the Ollama host. Concurrent callers share one run.
/// </summary>
public sealed class DependencyHealthProbe(HealthCheckService health, TimeProvider clock, IConfiguration configuration)
{
    private static readonly TimeSpan MaxWait = TimeSpan.FromSeconds(8);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private HealthReport? _report;
    private DateTimeOffset _at;

    public async Task<HealthReport> CheckAsync(CancellationToken ct)
    {
        var ttl = TimeSpan.FromSeconds(Math.Max(0, configuration.GetValue("Health:DependenciesCacheSeconds", 5)));
        await _gate.WaitAsync(ct);
        try
        {
            if (_report is not null && clock.GetUtcNow() - _at < ttl)
            {
                return _report;
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(MaxWait);
            _report = await health.CheckHealthAsync(r => r.Tags.Contains(HealthEndpoints.DependenciesTag), timeout.Token);
            _at = clock.GetUtcNow();
            return _report;
        }
        finally
        {
            _gate.Release();
        }
    }
}

/// <summary>One dependency: its name, status and an allow-listed code (<c>HealthCodes</c>).</summary>
public sealed record DependencyCheckDto(string Name, string Status, string Code);

/// <summary>Body of <c>GET /api/admin/dependencies</c>.</summary>
public sealed record DependencyHealthResponse(string Status, long TotalDurationMs, IReadOnlyList<DependencyCheckDto> Checks)
{
    public static DependencyHealthResponse From(HealthReport report) => new(
        report.Status.ToString(),
        (long)report.TotalDuration.TotalMilliseconds,
        report.Entries.Select(e => new DependencyCheckDto(e.Key, e.Value.Status.ToString(), HealthEndpoints.CodeOf(e.Value))).ToList());
}
