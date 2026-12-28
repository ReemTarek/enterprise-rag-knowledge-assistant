using EnterpriseRag.Infrastructure;
using EnterpriseRag.Infrastructure.Ai;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace EnterpriseRag.Infrastructure.Tests.Ai;

public sealed class OllamaHealthCheckTests
{
    private static Task<HealthCheckResult> Check(StubHandler handler)
    {
        var options = OllamaTest.Options();
        return new OllamaHealthCheck(OllamaTest.Http(handler, options), options).CheckHealthAsync(new HealthCheckContext(), CancellationToken.None);
    }

    [Fact]
    public async Task HealthCheck_Healthy_WhenBothModelsArePulled_IncludingImplicitLatestTag()
    {
        var handler = new StubHandler(_ => OllamaTest.Json(200, "{\"models\":[{\"name\":\"bge-m3:latest\"},{\"name\":\"qwen3:8b\"}]}"));

        var result = await Check(handler);

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Equal("ok", result.Data[HealthCodes.Key]);
        Assert.Equal("/api/tags", handler.Requests.Single().Path);
        Assert.Equal("GET", handler.Requests.Single().Method);
    }

    [Fact]
    public async Task HealthCheck_Unhealthy_WhenConfiguredModelMissingFromTags()
    {
        var handler = new StubHandler(_ => OllamaTest.Json(200, "{\"models\":[{\"name\":\"qwen3:8b\"},{\"name\":\"nomic-embed-text:latest\"}]}"));

        var result = await Check(handler);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Contains("bge-m3", result.Description);
        Assert.Equal("ollama_model_missing", result.Data[HealthCodes.Key]);
    }

    [Fact]
    public async Task HealthCheck_Unhealthy_WhenHostUnreachable_WithoutInternals()
    {
        var handler = new StubHandler((Func<StubRequest, HttpResponseMessage>)(_ => throw new HttpRequestException("No connection could be made to 10.1.2.3:11434")));

        var result = await Check(handler);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.DoesNotContain("10.1.2.3", result.Description);
        Assert.Equal("ollama_unreachable", result.Data[HealthCodes.Key]);
    }

    [Fact]
    public async Task HealthCheck_Unhealthy_WhenTagsReturnsServerError()
    {
        var result = await Check(new StubHandler(_ => OllamaTest.Json(500, "{}")));

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
    }
}
