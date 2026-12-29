using System.Text.Json;
using EnterpriseRag.Infrastructure;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace EnterpriseRag.API.Health;

public static class HealthEndpoints
{
    public const string LiveTag = "live";
    public const string ReadyTag = "ready";
    public const string DependenciesTag = "dependencies";

    public static IServiceCollection AddApiHealthChecks(this IServiceCollection services)
    {
        services.AddHealthChecks()
            .AddCheck("self", () => HealthCheckResult.Healthy(), tags: [LiveTag]);
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<DependencyHealthProbe>();
        return services;
    }

    /// <summary>
    /// Probes are anonymous (orchestrators carry no token); the bodies expose names and status only.
    /// The Ollama and Qdrant status is NOT here: it is the admin-only route <c>GET /api/admin/dependencies</c> (cached probe), and
    /// never part of readiness: the API and the CI container smoke test must be ready without Ollama.
    /// </summary>
    public static IEndpointRouteBuilder MapHealthEndpoints(this IEndpointRouteBuilder endpoints)
    {
        endpoints.MapHealthChecks("/health/live", new HealthCheckOptions
        {
            Predicate = r => r.Tags.Contains(LiveTag),
            ResponseWriter = WriteResponse,
        }).AllowAnonymous();
        endpoints.MapHealthChecks("/health/ready", new HealthCheckOptions
        {
            Predicate = r => r.Tags.Contains(ReadyTag),
            ResponseWriter = WriteResponse,
        }).AllowAnonymous();
        return endpoints;
    }

    // Names and status only: never exceptions, descriptions or Data (may carry connection details).
    private static Task WriteResponse(HttpContext context, HealthReport report)
    {
        context.Response.ContentType = "application/json; charset=utf-8";
        var payload = new
        {
            status = report.Status.ToString(),
            totalDurationMs = (long)report.TotalDuration.TotalMilliseconds,
            checks = report.Entries.Select(e => new { name = e.Key, status = e.Value.Status.ToString() }),
        };
        return context.Response.WriteAsync(JsonSerializer.Serialize(payload, JsonSerializerOptions.Web));
    }

    internal static string CodeOf(HealthReportEntry entry) =>
        entry.Data.TryGetValue(HealthCodes.Key, out var value) && value is string code && HealthCodes.All.Contains(code)
            ? code
            : entry.Status == HealthStatus.Healthy ? HealthCodes.Ok : "unavailable";
}
