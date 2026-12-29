using System.Net;
using System.Text.Json;
using EnterpriseRag.API.IntegrationTests.Support;
using EnterpriseRag.Application.Common;

namespace EnterpriseRag.API.IntegrationTests;

/// <summary>
/// <c>/health/ready</c> (SQL only) must stay up when Ollama and Qdrant are down: the CI container smoke test has neither.
/// <c>GET /api/admin/dependencies</c> (admin only; the anonymous probe is gone, see API_DESIGN) reports both by name, status and a stable code, and nothing else.
/// </summary>
[Collection(ApiDatabaseCollection.Name)]
public sealed class DependencyHealthTests(ApiDatabaseFixture db)
{
    private const string Route = "/api/admin/dependencies";

    private static async Task<string> AdminAsync(AnswerWorld world) => await ApiDatabaseFixture.AdminTokenAsync(world.Client);

    private static readonly Dictionary<string, string?> Unreachable = new()
    {
        ["Ai:Ollama:BaseUrl"] = "http://127.0.0.1:1",
        ["Qdrant:BaseUrl"] = "http://127.0.0.1:1",
    };

    private static async Task<(HttpStatusCode Status, string Raw, JsonElement Body)> GetAsync(AnswerWorld world, string path, string? token = null)
    {
        var response = await AuthHttp.SendAsync(world.Client, HttpMethod.Get, path, token);
        var raw = await response.Content.ReadAsStringAsync();
        return (response.StatusCode, raw, JsonDocument.Parse(raw).RootElement.Clone());
    }

    [Fact]
    public async Task Health_Ready_StaysHealthy_WhenOllamaAndQdrantAreDown()
    {
        await using var world = AnswerWorld.Create(db, Unreachable);
        world.Vectors.FailWith = new DependencyUnavailableException("vector_store_unavailable");

        var (status, raw, body) = await GetAsync(world, "/health/ready");

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Healthy", body.GetProperty("status").GetString());
        Assert.DoesNotContain("ollama", raw, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("qdrant", raw, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Health_Live_StaysHealthy_WhenOllamaAndQdrantAreDown()
    {
        await using var world = AnswerWorld.Create(db, Unreachable);

        Assert.Equal(HttpStatusCode.OK, (await world.Client.GetAsync("/health/live")).StatusCode);
    }

    [Fact]
    public async Task Health_Dependencies_ReportsEachDependencyByNameStatusAndCode_WithoutDetails()
    {
        await using var world = AnswerWorld.Create(db, Unreachable);
        world.Vectors.FailWith = new DependencyUnavailableException("vector_store_unavailable", new HttpRequestException("vectordb:6333"));

        var (status, raw, body) = await GetAsync(world, Route, await AdminAsync(world));

        Assert.Equal(HttpStatusCode.OK, status); // the route answered; the verdict is in the body (a 503 would read as "the API is down")
        Assert.Equal("Unhealthy", body.GetProperty("status").GetString());
        var checks = body.GetProperty("checks").EnumerateArray().ToDictionary(c => c.GetProperty("name").GetString()!);
        Assert.Equal(["ollama", "qdrant"], checks.Keys.Order());
        Assert.Equal("Unhealthy", checks["ollama"].GetProperty("status").GetString());
        Assert.Equal("ollama_unreachable", checks["ollama"].GetProperty("code").GetString());
        Assert.Equal("Unhealthy", checks["qdrant"].GetProperty("status").GetString());
        Assert.Equal("vector_store_unavailable", checks["qdrant"].GetProperty("code").GetString());
        Assert.All(checks.Values, c => Assert.Equal(["name", "status", "code"], c.EnumerateObject().Select(p => p.Name)));
        foreach (var detail in new[] { "127.0.0.1", "6333", "vectordb", "11434", "Exception", "refused", "bge-m3", "qwen3" })
        {
            Assert.DoesNotContain(detail, raw);
        }
    }

    [Fact]
    public async Task Health_Dependencies_AreHealthy_WhenOllamaHasBothModelsAndTheStoreAnswers()
    {
        await using var ollama = await FakeOllamaServer.StartAsync(AnswerWorld.Model + ":latest", "qwen3:8b");
        await using var world = AnswerWorld.Create(db, new Dictionary<string, string?> { ["Ai:Ollama:BaseUrl"] = ollama.BaseUrl });

        var (status, _, body) = await GetAsync(world, Route, await AdminAsync(world));

        Assert.Equal(HttpStatusCode.OK, status);
        Assert.Equal("Healthy", body.GetProperty("status").GetString());
        Assert.All(body.GetProperty("checks").EnumerateArray(), c => Assert.Equal("ok", c.GetProperty("code").GetString()));
    }

    [Fact]
    public async Task Health_Dependencies_ReportAMissingModelWithItsOwnCode_WithoutNamingTheModel()
    {
        await using var ollama = await FakeOllamaServer.StartAsync("qwen3:8b");
        await using var world = AnswerWorld.Create(db, new Dictionary<string, string?> { ["Ai:Ollama:BaseUrl"] = ollama.BaseUrl });

        var (status, raw, body) = await GetAsync(world, Route, await AdminAsync(world));

        Assert.Equal(HttpStatusCode.OK, status); // the route answered; the verdict is in the body (a 503 would read as "the API is down")
        var checks = body.GetProperty("checks").EnumerateArray().ToDictionary(c => c.GetProperty("name").GetString()!);
        Assert.Equal("ollama_model_missing", checks["ollama"].GetProperty("code").GetString());
        Assert.Equal("ok", checks["qdrant"].GetProperty("code").GetString());
        Assert.DoesNotContain(AnswerWorld.Model, raw);
    }

    [Fact]
    public async Task Health_Dependencies_AreNotPartOfReadiness()
    {
        await using var world = AnswerWorld.Create(db, Unreachable);

        var ready = await GetAsync(world, "/health/ready");
        var dependencies = await GetAsync(world, Route, await AdminAsync(world));

        Assert.Equal(HttpStatusCode.OK, ready.Status);
        Assert.Equal("Unhealthy", dependencies.Body.GetProperty("status").GetString());
        Assert.DoesNotContain(ready.Body.GetProperty("checks").EnumerateArray(), c => c.GetProperty("name").GetString() is "ollama" or "qdrant");
    }

    [Fact]
    public async Task Dependencies_Route_IsAdminOnly_AdminOk_MemberForbidden_AnonymousUnauthorized()
    {
        await using var world = AnswerWorld.Create(db, Unreachable);
        var member = await KnowledgeBaseApi.CreateUserAsync(world.Factory, "member");

        Assert.Equal(HttpStatusCode.OK, (await world.Client.SendAsync(Get(await AdminAsync(world)))).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await world.Client.SendAsync(Get(member.Token))).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await world.Client.SendAsync(Get(null))).StatusCode);

        static HttpRequestMessage Get(string? token)
        {
            var request = new HttpRequestMessage(HttpMethod.Get, Route);
            if (token is not null)
            {
                request.Headers.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", token);
            }

            return request;
        }
    }

    [Fact]
    public async Task Health_Dependencies_AnonymousProbeIsGone()
    {
        await using var world = AnswerWorld.Create(db, Unreachable);

        Assert.Equal(HttpStatusCode.Unauthorized, (await world.Client.GetAsync("/health/dependencies")).StatusCode); // unknown paths fall under the authenticated default policy
    }
}
