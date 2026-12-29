using System.Net;
using System.Text.Json;

namespace EnterpriseRag.API.IntegrationTests;

/// <summary>
/// Dependency failures end as 503 problems that carry a stable code only: never the exception message, the inner exception, a host,
/// a URL or a type name. The faulty endpoints are test controllers inside the real pipeline (routing, exception handler, problem details).
/// </summary>
public sealed class DependencyErrorMappingTests : IAsyncLifetime
{
    private ApiFactory _factory = null!;
    private HttpClient _client = null!;

    public Task InitializeAsync()
    {
        _factory = new ApiFactory();
        _client = _factory.CreateClient();
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
    }

    [Theory]
    [InlineData("embedding_unavailable")]
    [InlineData("chat_unavailable")]
    [InlineData("vector_store_unavailable")]
    [InlineData("timeout")]
    [InlineData("database_unavailable")]
    public async Task DependencyUnavailable_IsA503_WithTheStableCodeOnly(string code)
    {
        var response = await _client.GetAsync($"/test/unavailable/{code}");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var raw = await response.Content.ReadAsStringAsync();
        var body = JsonDocument.Parse(raw).RootElement;
        Assert.Equal(code, body.GetProperty("code").GetString());
        Assert.Equal("https://enterprise-rag.local/problems/service-unavailable", body.GetProperty("type").GetString());
        Assert.Equal(503, body.GetProperty("status").GetInt32());
        Assert.True(body.TryGetProperty("correlationId", out _));
        Assert.DoesNotContain(ApiFactory.SecretMessage, raw);
        Assert.DoesNotContain("Exception", raw);
        Assert.DoesNotContain("A required service is unavailable", raw);
        Assert.False(response.Headers.Contains("Retry-After"));
    }

    [Fact]
    public async Task UnknownDependencyCode_IsNotEchoed_ItBecomesTheGenericCode()
    {
        var response = await _client.GetAsync("/test/unavailable/some-internal-host:6333");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var raw = await response.Content.ReadAsStringAsync();
        Assert.Equal("dependency_unavailable", JsonDocument.Parse(raw).RootElement.GetProperty("code").GetString());
        Assert.DoesNotContain("6333", raw);
    }

    [Fact]
    public async Task ServiceBusy_IsA503_WithRetryAfter_AndTheBusyCode()
    {
        var response = await _client.GetAsync("/test/busy");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        Assert.Equal("5", Assert.Single(response.Headers.GetValues("Retry-After")));
        var raw = await response.Content.ReadAsStringAsync();
        var body = JsonDocument.Parse(raw).RootElement;
        Assert.Equal("busy", body.GetProperty("code").GetString());
        Assert.Equal("https://enterprise-rag.local/problems/service-unavailable", body.GetProperty("type").GetString());
        Assert.DoesNotContain("The service is busy; try again shortly.", raw); // the exception message
    }

    [Fact]
    public async Task IndexMismatch_IsA503_WithItsOwnProblemType_AndNoReason()
    {
        var response = await _client.GetAsync("/test/index-mismatch");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var raw = await response.Content.ReadAsStringAsync();
        var body = JsonDocument.Parse(raw).RootElement;
        Assert.Equal("index_mismatch", body.GetProperty("code").GetString());
        Assert.Equal("https://enterprise-rag.local/problems/index-mismatch", body.GetProperty("type").GetString());
        Assert.DoesNotContain(ApiFactory.SecretMessage, raw);
        Assert.DoesNotContain("embedding_model_changed", raw);
    }

    [Theory]
    [InlineData("ai_request_rejected")]
    [InlineData("ai_response_invalid")]
    public async Task OllamaRejectionOrUnreadableAnswer_IsA503_WithItsStableCode_NotAnErrorLoggedFiveHundred(string code)
    {
        var response = await _client.GetAsync($"/test/ai-fault/{code}");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
        var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(code, body.GetProperty("code").GetString());
        Assert.Equal("https://enterprise-rag.local/problems/service-unavailable", body.GetProperty("type").GetString());
    }

    [Fact]
    public async Task OtherInvalidOperations_StayAnInternalError_AndNeverEchoTheirMessage()
    {
        var response = await _client.GetAsync("/test/ai-fault/" + ApiFactory.SecretMessage);

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
        Assert.DoesNotContain(ApiFactory.SecretMessage, await response.Content.ReadAsStringAsync());
    }
}
