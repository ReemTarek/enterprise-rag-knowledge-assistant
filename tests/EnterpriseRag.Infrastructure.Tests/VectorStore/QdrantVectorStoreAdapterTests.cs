using System.Net;
using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Infrastructure.Tests.Ai;
using EnterpriseRag.Infrastructure.VectorStore;
using EnterpriseRag.Shared.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace EnterpriseRag.Infrastructure.Tests.VectorStore;

/// <summary>Adapter-only behaviour (HTTP details, errors, headers) through a stub handler: no Docker needed.</summary>
public sealed class QdrantVectorStoreAdapterTests
{
    private static QdrantVectorStore Store(StubHandler handler, Action<QdrantOptions>? configure = null, CapturingLogger<QdrantVectorStore>? logger = null)
    {
        var options = new QdrantOptions { BaseUrl = "http://qdrant.secret-host.test:6333", TimeoutSeconds = 5 };
        configure?.Invoke(options);
        return new QdrantVectorStore(
            new HttpClient(handler) { BaseAddress = new Uri(options.BaseUrl), Timeout = Timeout.InfiniteTimeSpan },
            options,
            logger ?? new CapturingLogger<QdrantVectorStore>());
    }

    private static readonly VectorSearchFilter OneKb = new([Guid.NewGuid()], OnlyActive: true);

    [Fact]
    public async Task Search_WithEmptyKnowledgeBaseList_SendsNoHttpRequest()
    {
        var handler = new StubHandler(_ => OllamaTest.Json(200, "{}"));

        var hits = await Store(handler).SearchAsync("c", new float[4], new VectorSearchFilter([], OnlyActive: true), 5, 0f, CancellationToken.None);

        Assert.Empty(hits);
        Assert.Equal(0, handler.Calls);
    }

    private static string Hit(Guid id, Guid kb, bool active, string text = "t") =>
        "{\"id\":\"" + id + "\",\"score\":0.9,\"payload\":{\"knowledgeBaseId\":\"" + kb + "\",\"documentId\":\"" + Guid.NewGuid()
        + "\",\"versionId\":\"" + Guid.NewGuid() + "\",\"chunkIndex\":0,\"isActive\":" + (active ? "true" : "false")
        + ",\"text\":\"" + text + "\",\"pageStart\":null,\"pageEnd\":null,\"heading\":null}}";

    [Fact]
    public async Task Search_DropsHitsOutsideTheFilter_EvenIfQdrantReturnsThem()
    {
        // Defence in depth (RF3): a leaked foreign-knowledge-base hit or an inactive hit must never reach the caller.
        var allowed = Guid.NewGuid();
        var foreign = Guid.NewGuid();
        var good = Guid.NewGuid();
        var body = "{\"result\":{\"points\":[" + Hit(Guid.NewGuid(), foreign, true, "LEAK") + "," + Hit(Guid.NewGuid(), allowed, false, "STALE") + "," + Hit(good, allowed, true) + "]}}";
        var handler = new StubHandler(_ => OllamaTest.Json(200, body));

        var hits = await Store(handler).SearchAsync("c", new float[4], new VectorSearchFilter([allowed], OnlyActive: true), 10, 0f, CancellationToken.None);

        Assert.Equal(good, Assert.Single(hits).Id);
    }

    [Fact]
    public async Task Search_WithoutOnlyActive_KeepsInactiveHitsOfAllowedKnowledgeBases_ButStillDropsForeignOnes()
    {
        var allowed = Guid.NewGuid();
        var body = "{\"result\":{\"points\":[" + Hit(Guid.NewGuid(), Guid.NewGuid(), true) + "," + Hit(Guid.NewGuid(), allowed, false) + "]}}";
        var handler = new StubHandler(_ => OllamaTest.Json(200, body));

        var hits = await Store(handler).SearchAsync("c", new float[4], new VectorSearchFilter([allowed], OnlyActive: false), 10, 0f, CancellationToken.None);

        Assert.False(Assert.Single(hits).Payload.IsActive);
    }

    [Fact]
    public async Task Search_NullArguments_ThrowArgumentNull_AndSendNothing()
    {
        var handler = new StubHandler(_ => OllamaTest.Json(200, "{}"));
        var store = Store(handler);

        await Assert.ThrowsAsync<ArgumentNullException>(() => store.SearchAsync("c", new float[4], null!, 5, 0f, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentNullException>(() => store.SearchAsync("c", new float[4], new VectorSearchFilter(null!, true), 5, 0f, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentNullException>(() => store.SearchAsync("c", null!, OneKb, 5, 0f, CancellationToken.None));
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData(0, 0f)]
    [InlineData(-1, 0f)]
    [InlineData(5, float.NaN)]
    [InlineData(5, float.PositiveInfinity)]
    [InlineData(5, float.NegativeInfinity)]
    public async Task Search_InvalidLimitOrThreshold_ThrowsArgumentOutOfRange_EvenWithAnEmptyKnowledgeBaseList(int limit, float threshold)
    {
        var handler = new StubHandler(_ => OllamaTest.Json(200, "{}"));

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => Store(handler).SearchAsync("c", new float[4], new VectorSearchFilter([], true), limit, threshold, CancellationToken.None));
        Assert.Equal(0, handler.Calls);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Upper")]
    [InlineData("has space")]
    [InlineData("a/b")]
    [InlineData("a..b/../c")]
    [InlineData("a?b=c")]
    [InlineData("a%2Fb")]
    [InlineData("é")]
    public async Task EveryOperation_RejectsInvalidCollectionNames_BeforeAnyRequest(string name)
    {
        var handler = new StubHandler(_ => OllamaTest.Json(200, "{}"));
        var store = Store(handler);
        var id = Guid.NewGuid();
        var point = new VectorPoint(id, new float[4], new ChunkPayload(id, id, id, 0, true, "t", null, null, null));

        await Assert.ThrowsAsync<ArgumentException>(() => store.EnsureCollectionAsync(name, 4, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => store.GetCollectionAsync(name, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => store.UpsertAsync(name, [point], CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => store.SearchAsync(name, new float[4], OneKb, 5, 0f, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => store.SetActiveAsync(name, id, true, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => store.CountByVersionAsync(name, id, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => store.DeleteByVersionAsync(name, id, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => store.DeleteByDocumentAsync(name, id, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => store.DeleteCollectionAsync(name, CancellationToken.None));
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task OverlongCollectionName_IsRejected_AndMaxLengthIsAccepted()
    {
        var handler = new StubHandler(_ => OllamaTest.Json(200, "{\"result\":{\"count\":0}}"));
        var store = Store(handler);

        await Assert.ThrowsAsync<ArgumentException>(() => store.CountByVersionAsync(new string('a', 65), Guid.NewGuid(), CancellationToken.None));
        await store.CountByVersionAsync(new string('a', 64), Guid.NewGuid(), CancellationToken.None);
        await store.CountByVersionAsync("chunks-bge-m3_1024-0a1b2c3d", Guid.NewGuid(), CancellationToken.None);
        Assert.Equal(2, handler.Calls);
    }

    [Fact]
    public async Task Search_WhenQdrantUnreachable_ThrowsVectorStoreUnavailable_WithoutUrlInMessage()
    {
        var handler = new StubHandler((Func<StubRequest, HttpResponseMessage>)(_ => throw new HttpRequestException("No connection could be made to qdrant.secret-host.test:6333")));
        var logger = new CapturingLogger<QdrantVectorStore>();

        var ex = await Assert.ThrowsAsync<DependencyUnavailableException>(
            () => Store(handler, logger: logger).SearchAsync("c", new float[4], OneKb, 5, 0f, CancellationToken.None));

        Assert.Equal(FailureReasonCodes.VectorStoreUnavailable, ex.Code);
        Assert.DoesNotContain("secret-host", ex.Message);
        Assert.DoesNotContain(logger.Messages, m => m.Contains("secret-host", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(500)]
    [InlineData(503)]
    public async Task ServerErrors_AreVectorStoreUnavailable(int status)
    {
        var handler = new StubHandler(_ => OllamaTest.Json(status, "{\"status\":{\"error\":\"SECRET-BODY\"}}"));

        var ex = await Assert.ThrowsAsync<DependencyUnavailableException>(
            () => Store(handler).CountByVersionAsync("c", Guid.NewGuid(), CancellationToken.None));

        Assert.Equal(FailureReasonCodes.VectorStoreUnavailable, ex.Code);
        Assert.DoesNotContain("SECRET-BODY", ex.ToString());
    }

    [Fact]
    public async Task Timeout_IsVectorStoreUnavailable()
    {
        var handler = new StubHandler(async r =>
        {
            await Task.Delay(Timeout.Infinite, r.CancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        var ex = await Assert.ThrowsAsync<DependencyUnavailableException>(
            () => Store(handler, o => o.TimeoutSeconds = 1).CountByVersionAsync("c", Guid.NewGuid(), CancellationToken.None));

        Assert.Equal(FailureReasonCodes.VectorStoreUnavailable, ex.Code);
    }

    [Fact]
    public async Task CallerCancellation_PropagatesAsCancellation()
    {
        using var cts = new CancellationTokenSource();
        var handler = new StubHandler(async r =>
        {
            await cts.CancelAsync();
            await Task.Delay(Timeout.Infinite, r.CancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Store(handler).CountByVersionAsync("c", Guid.NewGuid(), cts.Token));
    }

    [Fact]
    public async Task ApiKey_IsSentAsHeader_WhenConfigured_AndOmittedOtherwise()
    {
        var seen = new List<string?>();
        var handler = new StubHandler(r => OllamaTest.Json(200, "{\"result\":{\"count\":0}}"));
        var keyed = new HttpClient(new HeaderSpy(handler, seen)) { BaseAddress = new Uri("http://q.test") };

        await new QdrantVectorStore(keyed, new QdrantOptions { ApiKey = "k-123" }, new CapturingLogger<QdrantVectorStore>())
            .CountByVersionAsync("c", Guid.NewGuid(), CancellationToken.None);
        await new QdrantVectorStore(keyed, new QdrantOptions(), new CapturingLogger<QdrantVectorStore>())
            .CountByVersionAsync("c", Guid.NewGuid(), CancellationToken.None);

        Assert.Equal(["k-123", null], seen);
    }

    [Fact]
    public async Task Rejection_ThrowsInvalidOperation_WithoutEchoingBody()
    {
        var handler = new StubHandler(_ => OllamaTest.Json(400, "{\"status\":{\"error\":\"SECRET-BODY\"}}"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Store(handler).UpsertAsync("c", [new VectorPoint(Guid.NewGuid(), new float[4], new ChunkPayload(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 0, true, "SECRET-TEXT", null, null, null))], CancellationToken.None));

        Assert.Equal("vector_store_rejected", ex.Message);
        Assert.DoesNotContain("SECRET", ex.ToString());
    }

    [Fact]
    public async Task Logs_NeverContainChunkText()
    {
        var logger = new CapturingLogger<QdrantVectorStore>();
        var handler = new StubHandler(_ => OllamaTest.Json(500, "{}"));

        await Record.ExceptionAsync(() => Store(handler, logger: logger).UpsertAsync(
            "c", [new VectorPoint(Guid.NewGuid(), new float[4], new ChunkPayload(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 0, true, "SECRET-TEXT", null, null, null))], CancellationToken.None));

        Assert.NotEmpty(logger.Messages);
        Assert.DoesNotContain(logger.Messages, m => m.Contains("SECRET", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Upsert_UsesWaitTrue_SoWritesAreVisibleBeforeItReturns()
    {
        var handler = new StubHandler(_ => OllamaTest.Json(200, "{\"status\":\"ok\"}"));
        var point = new VectorPoint(Guid.NewGuid(), new float[4], new ChunkPayload(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 0, true, "t", null, null, null));

        await Store(handler).UpsertAsync("my-collection", [point], CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("PUT", request.Method);
        Assert.Equal("/collections/my-collection/points", request.Path);
        Assert.Contains("wait=true", request.Query);
    }

    [Fact]
    public async Task EmptyUpsert_SendsNothing()
    {
        var handler = new StubHandler(_ => OllamaTest.Json(200, "{}"));

        await Store(handler).UpsertAsync("c", [], CancellationToken.None);

        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public void AddQdrantVectorStore_RegistersTheAdapter_FromConfiguration()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Qdrant:BaseUrl"] = "http://qdrant:6333", ["Qdrant:ApiKey"] = "abc" })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddQdrantVectorStore(config);
        using var sp = services.BuildServiceProvider();

        Assert.IsType<QdrantVectorStore>(sp.GetRequiredService<IVectorStore>());
        Assert.Equal("abc", sp.GetRequiredService<IOptions<QdrantOptions>>().Value.ApiKey);
    }

    private sealed class HeaderSpy(HttpMessageHandler inner, List<string?> seen) : DelegatingHandler(inner)
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            seen.Add(request.Headers.TryGetValues("api-key", out var values) ? values.Single() : null);
            return base.SendAsync(request, cancellationToken);
        }
    }
}
