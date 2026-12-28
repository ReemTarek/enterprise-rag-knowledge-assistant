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
    /// <c>/health/dependencies</c> (Ollama, Qdrant: name, status and a stable code from <see cref="HealthCodes"/>) is cached for a few
    /// seconds because each call reaches out to those hosts, and is NEVER part of <c>/health/ready</c>: the API and the CI container
    /// smoke test must be ready without Ollama.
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
        endpoints.MapGet("/health/dependencies", async (HttpContext context, DependencyHealthProbe probe) =>
        {
            var report = await probe.CheckAsync(context.RequestAborted);
            context.Response.Headers.CacheControl = "no-store";
            context.Response.StatusCode = report.Status == HealthStatus.Unhealthy
                ? StatusCodes.Status503ServiceUnavailable
                : StatusCodes.Status200OK;
            await WriteResponse(context, report, includeCodes: true);
        }).AllowAnonymous();
        return endpoints;
    }

    private static Task WriteResponse(HttpContext context, HealthReport report) => WriteResponse(context, report, includeCodes: false);

    // Names, status and (dependencies only) an allow-listed code: never exceptions, descriptions or Data (may carry connection details).
    private static Task WriteResponse(HttpContext context, HealthReport report, bool includeCodes)
    {
        context.Response.ContentType = "application/json; charset=utf-8";
        var payload = new
        {
            status = report.Status.ToString(),
            totalDurationMs = (long)report.TotalDuration.TotalMilliseconds,
            checks = report.Entries.Select(e => includeCodes
                ? (object)new { name = e.Key, status = e.Value.Status.ToString(), code = CodeOf(e.Value) }
                : new { name = e.Key, status = e.Value.Status.ToString() }),
        };
        return context.Response.WriteAsync(JsonSerializer.Serialize(payload, JsonSerializerOptions.Web));
    }

    private static string CodeOf(HealthReportEntry entry) =>
        entry.Data.TryGetValue(HealthCodes.Key, out var value) && value is string code && HealthCodes.All.Contains(code)
            ? code
            : entry.Status == HealthStatus.Healthy ? HealthCodes.Ok : "unavailable";
}
