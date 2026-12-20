using System.Net;
using System.Text.Json;
using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Infrastructure.Ai;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Infrastructure.Tests.Ai;

public sealed class OllamaEmbeddingServiceTests
{
    /// <summary>Answers /api/embed with one 4-float vector per input: [text length, call number, input index, 0].</summary>
    private static HttpResponseMessage EchoVectors(StubRequest request)
    {
        var inputs = request.Json.GetProperty("input").EnumerateArray().Select(e => e.GetString()!).ToList();
        var rows = inputs.Select((text, i) => $"[{text.Length},{request.Number},{i},0]");
        return OllamaTest.Json(200, "{\"embeddings\":[" + string.Join(",", rows) + "]}");
    }

    private static OllamaEmbeddingService Service(StubHandler handler, OllamaOptions? options = null)
    {
        options ??= OllamaTest.Options();
        return new OllamaEmbeddingService(OllamaTest.Http(handler, options), options);
    }

    [Fact]
    public async Task Embed_PostsBatchToApiEmbed_AndReturnsVectorsInInputOrder()
    {
        var handler = new StubHandler(EchoVectors);

        var vectors = await Service(handler).EmbedAsync(["a", "bb", "ccc"], EmbeddingPurpose.Document, CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("POST", request.Method);
        Assert.Equal("/api/embed", request.Path);
        Assert.Equal("bge-m3", request.Json.GetProperty("model").GetString());
        Assert.Equal(["a", "bb", "ccc"], request.Json.GetProperty("input").EnumerateArray().Select(e => e.GetString()));
        Assert.Equal([1f, 2f, 3f], vectors.Select(v => v[0]));
        Assert.All(vectors, v => Assert.Equal(4, v.Length));
    }

    [Fact]
    public async Task Embed_SplitsIntoBatchesOfEmbeddingBatchSize()
    {
        var handler = new StubHandler(EchoVectors);
        var inputs = Enumerable.Range(0, 40).Select(i => new string('x', i + 1)).ToList();

        var vectors = await Service(handler).EmbedAsync(inputs, EmbeddingPurpose.Document, CancellationToken.None);

        Assert.Equal(3, handler.Calls);
        Assert.Equal([16, 16, 8], handler.Requests.OrderBy(r => r.Number).Select(r => r.Json.GetProperty("input").GetArrayLength()));
        Assert.Equal(40, vectors.Count);
        Assert.Equal(Enumerable.Range(1, 40).Select(i => (float)i), vectors.Select(v => v[0])); // length i+1 in input order
    }

    [Fact]
    public async Task Embed_EmptyInput_MakesNoCall()
    {
        var handler = new StubHandler(EchoVectors);

        var vectors = await Service(handler).EmbedAsync([], EmbeddingPurpose.Query, CancellationToken.None);

        Assert.Empty(vectors);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task Embed_ResponseWithWrongDimension_Throws()
    {
        var handler = new StubHandler(_ => OllamaTest.Json(200, "{\"embeddings\":[[0.1,0.2,0.3]]}"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Service(handler).EmbedAsync(["secret document text"], EmbeddingPurpose.Document, CancellationToken.None));

        Assert.DoesNotContain("secret", ex.Message);
        Assert.DoesNotContain("0.1", ex.Message);
    }

    [Fact]
    public async Task Embed_ResponseWithWrongVectorCount_Throws()
    {
        var handler = new StubHandler(_ => OllamaTest.Json(200, "{\"embeddings\":[[1,2,3,4]]}"));

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => Service(handler).EmbedAsync(["a", "b"], EmbeddingPurpose.Document, CancellationToken.None));
    }

    [Fact]
    public async Task Embed_AppliesConfiguredPrefixPerPurpose()
    {
        var options = OllamaTest.Options(o =>
        {
            o.QueryPrefix = "search_query: ";
            o.DocumentPrefix = "search_document: ";
        });
        var handler = new StubHandler(EchoVectors);
        var service = Service(handler, options);

        await service.EmbedAsync(["hello"], EmbeddingPurpose.Query, CancellationToken.None);
        await service.EmbedAsync(["hello"], EmbeddingPurpose.Document, CancellationToken.None);

        var sent = handler.Requests.OrderBy(r => r.Number).Select(r => r.Json.GetProperty("input")[0].GetString()).ToList();
        Assert.Equal(["search_query: hello", "search_document: hello"], sent);
    }

    [Fact]
    public async Task Embed_NoPrefixConfigured_SendsTextUnchanged()
    {
        var handler = new StubHandler(EchoVectors);

        await Service(handler).EmbedAsync(["hello"], EmbeddingPurpose.Query, CancellationToken.None);

        Assert.Equal("hello", handler.Requests.Single().Json.GetProperty("input")[0].GetString());
    }

    [Fact]
    public async Task Embed_ConnectionRefused_IsRetriedThreeTimes_ThenThrowsDependencyUnavailable()
    {
        var handler = new StubHandler((Func<StubRequest, HttpResponseMessage>)(_ => throw new HttpRequestException("connection refused")));

        var ex = await Assert.ThrowsAsync<DependencyUnavailableException>(
            () => Service(handler).EmbedAsync(["a"], EmbeddingPurpose.Document, CancellationToken.None));

        Assert.Equal("embedding_unavailable", ex.Code);
        Assert.Equal(3, handler.Calls);
    }

    [Fact]
    public async Task Embed_503_IsRetriedThreeTimes_ThenThrowsDependencyUnavailable()
    {
        var handler = new StubHandler(_ => OllamaTest.Json(503, "{\"error\":\"overloaded\"}"));

        var ex = await Assert.ThrowsAsync<DependencyUnavailableException>(
            () => Service(handler).EmbedAsync(["a"], EmbeddingPurpose.Document, CancellationToken.None));

        Assert.Equal("embedding_unavailable", ex.Code);
        Assert.Equal(3, handler.Calls);
    }

    [Fact]
    public async Task Embed_TransientFailureThenSuccess_ReturnsVectors()
    {
        var handler = new StubHandler(r => r.Number < 3 ? OllamaTest.Json(500, "{}") : EchoVectors(r));

        var vectors = await Service(handler).EmbedAsync(["a"], EmbeddingPurpose.Document, CancellationToken.None);

        Assert.Single(vectors);
        Assert.Equal(3, handler.Calls);
    }

    [Fact]
    public async Task Embed_Timeout_ThrowsDependencyUnavailableTimeout()
    {
        // HttpClient reports its own timeout as a TaskCanceledException while the caller's token is not cancelled.
        var handler = new StubHandler((Func<StubRequest, HttpResponseMessage>)(_ => throw new TaskCanceledException("timed out")));

        var ex = await Assert.ThrowsAsync<DependencyUnavailableException>(
            () => Service(handler).EmbedAsync(["a"], EmbeddingPurpose.Document, CancellationToken.None));

        Assert.Equal("timeout", ex.Code);
    }

    [Fact]
    public async Task Embed_400_IsNotRetried()
    {
        var handler = new StubHandler(_ => OllamaTest.Json(400, "{\"error\":\"bad\"}"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => Service(handler).EmbedAsync(["a"], EmbeddingPurpose.Document, CancellationToken.None));

        Assert.Equal("ai_request_rejected", ex.Message);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Embed_404ModelMissing_IsDependencyUnavailable_AndNotRetried()
    {
        var handler = new StubHandler(_ => OllamaTest.Json(404, "{\"error\":\"model not found\"}"));

        var ex = await Assert.ThrowsAsync<DependencyUnavailableException>(
            () => Service(handler).EmbedAsync(["a"], EmbeddingPurpose.Document, CancellationToken.None));

        Assert.Equal("embedding_unavailable", ex.Code);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Embed_CallerCancellation_PropagatesAsCancellation_NotWrapped()
    {
        using var cts = new CancellationTokenSource();
        var handler = new StubHandler(async _ =>
        {
            await cts.CancelAsync();
            await Task.Delay(Timeout.Infinite, cts.Token);
            return new HttpResponseMessage(HttpStatusCode.OK);
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => Service(handler).EmbedAsync(["a"], EmbeddingPurpose.Document, cts.Token));
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public void Embed_ExposesConfiguredModelAndDimensions()
    {
        var service = Service(new StubHandler(EchoVectors));

        Assert.Equal("bge-m3", service.Model);
        Assert.Equal(4, service.Dimensions);
    }

    [Fact]
    public async Task Errors_NeverContainRequestOrResponseText()
    {
        const string marker = "SECRET-MARKER-9f3a";
        var logger = new CapturingLogger<OllamaHttpClient>();
        var options = OllamaTest.Options();

        foreach (var status in new[] { 500, 400, 404 })
        {
            var handler = new StubHandler(_ => OllamaTest.Json(status, "{\"error\":\"" + marker + "\"}"));
            var service = new OllamaEmbeddingService(OllamaTest.Http(handler, options, logger), options);

            var ex = await Record.ExceptionAsync(() => service.EmbedAsync([marker + " document"], EmbeddingPurpose.Document, CancellationToken.None));

            Assert.NotNull(ex);
            Assert.DoesNotContain(marker, ex.ToString());
        }

        var thrower = new StubHandler((Func<StubRequest, HttpResponseMessage>)(_ => throw new HttpRequestException("refused")));
        var viaException = new OllamaEmbeddingService(OllamaTest.Http(thrower, options, logger), options);
        var ex2 = await Record.ExceptionAsync(() => viaException.EmbedAsync([marker], EmbeddingPurpose.Query, CancellationToken.None));
        Assert.NotNull(ex2);
        Assert.DoesNotContain(marker, ex2.ToString());

        Assert.NotEmpty(logger.Messages);
        Assert.DoesNotContain(logger.Messages, m => m.Contains(marker, StringComparison.Ordinal));
    }
}
