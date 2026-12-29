using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Infrastructure.Ai;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Infrastructure.Tests.Ai;

public sealed class OllamaChatCompletionServiceTests
{
    private static HttpResponseMessage Reply(string content) =>
        OllamaTest.Json(200, System.Text.Json.JsonSerializer.Serialize(new { message = new { role = "assistant", content }, done = true }));

    private static ChatCompletionRequest Request(string user = "question") =>
        new([new PromptMessage(PromptRole.System, "be brief"), new PromptMessage(PromptRole.User, user)]);

    private static OllamaChatCompletionService Service(StubHandler handler, OllamaOptions? options = null)
    {
        options ??= OllamaTest.Options();
        return new OllamaChatCompletionService(OllamaTest.Http(handler, options), options);
    }

    [Fact]
    public async Task Chat_SendsStreamFalseThinkFalseAndNumCtx()
    {
        var handler = new StubHandler(_ => Reply("Hello"));

        var result = await Service(handler).CompleteAsync(Request(), CancellationToken.None);

        var request = Assert.Single(handler.Requests);
        Assert.Equal("/api/chat", request.Path);
        var json = request.Json;
        Assert.Equal("qwen3:8b", json.GetProperty("model").GetString());
        Assert.False(json.GetProperty("stream").GetBoolean());
        Assert.False(json.GetProperty("think").GetBoolean());
        Assert.Equal(6144, json.GetProperty("options").GetProperty("num_ctx").GetInt32());
        Assert.False(json.GetProperty("options").TryGetProperty("num_predict", out _));
        var messages = json.GetProperty("messages");
        Assert.Equal("system", messages[0].GetProperty("role").GetString());
        Assert.Equal("user", messages[1].GetProperty("role").GetString());
        Assert.Equal("question", messages[1].GetProperty("content").GetString());
        Assert.Equal("Hello", result.Text);
    }

    [Fact]
    public async Task Chat_SendsMaxOutputTokensAsNumPredict()
    {
        var handler = new StubHandler(_ => Reply("Hello"));

        await Service(handler).CompleteAsync(Request() with { MaxOutputTokens = 700 }, CancellationToken.None);

        var options = Assert.Single(handler.Requests).Json.GetProperty("options");
        Assert.Equal(700, options.GetProperty("num_predict").GetInt32());
        Assert.Equal(6144, options.GetProperty("num_ctx").GetInt32());
    }

    [Fact]
    public async Task Chat_SendsKeepAliveFromConfiguration()
    {
        var handler = new StubHandler(_ => Reply("ok"));
        await Service(handler).CompleteAsync(Request(), CancellationToken.None);
        var custom = Service(handler, OllamaTest.Options(o => o.KeepAlive = "1h"));
        await custom.CompleteAsync(Request(), CancellationToken.None);

        Assert.Equal(["30m", "1h"], handler.Requests.OrderBy(r => r.Number).Select(r => r.Json.GetProperty("keep_alive").GetString()));
    }

    [Theory]
    [InlineData("-1", System.Text.Json.JsonValueKind.Number)]
    [InlineData("3600", System.Text.Json.JsonValueKind.Number)]
    [InlineData("0", System.Text.Json.JsonValueKind.Number)]
    [InlineData("30m", System.Text.Json.JsonValueKind.String)]
    [InlineData("-1m", System.Text.Json.JsonValueKind.String)]
    [InlineData("1h30m", System.Text.Json.JsonValueKind.String)]
    public async Task Chat_KeepAlive_IsSentInTheShapeOllamaAccepts(string configured, System.Text.Json.JsonValueKind kind)
    {
        // Ollama answers 400 for a bare number sent as a JSON string ("-1", "3600"): whole numbers go out as JSON numbers.
        var handler = new StubHandler(_ => Reply("ok"));
        await Service(handler, OllamaTest.Options(o => o.KeepAlive = configured)).CompleteAsync(Request(), CancellationToken.None);

        var sent = handler.Requests.Single().Json.GetProperty("keep_alive");
        Assert.Equal(kind, sent.ValueKind);
        Assert.Equal(configured, sent.GetRawText().Trim('"'));
    }

    [Fact]
    public async Task Chat_EveryCall_SendsIdenticalLoadOptions()
    {
        // A different num_ctx or keep_alive between calls makes Ollama reload the model (measured: 11-15 s per call).
        var handler = new StubHandler(_ => Reply("ok"));
        var service = Service(handler);

        await service.CompleteAsync(Request("first"), CancellationToken.None);
        await service.CompleteAsync(Request("second") with { MaxOutputTokens = 128 }, CancellationToken.None);
        await service.CompleteAsync(Request("a much longer third question " + new string('x', 5000)), CancellationToken.None);

        var calls = handler.Requests.OrderBy(r => r.Number).Select(r => r.Json).ToList();
        Assert.Equal(3, calls.Count);
        Assert.All(calls, j => Assert.Equal(6144, j.GetProperty("options").GetProperty("num_ctx").GetInt32()));
        Assert.All(calls, j => Assert.Equal("30m", j.GetProperty("keep_alive").GetString()));
        Assert.All(calls, j => Assert.Equal("qwen3:8b", j.GetProperty("model").GetString()));
    }

    [Fact]
    public async Task Chat_IOException_IsNotRetried()
    {
        var handler = new StubHandler((Func<StubRequest, HttpResponseMessage>)(_ => throw new IOException("connection reset")));

        var ex = await Assert.ThrowsAsync<DependencyUnavailableException>(() => Service(handler).CompleteAsync(Request(), CancellationToken.None));

        Assert.Equal("chat_unavailable", ex.Code);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Chat_MaxOutputTokens_IsSentAsNumPredict()
    {
        var handler = new StubHandler(_ => Reply("ok"));

        await Service(handler).CompleteAsync(Request() with { MaxOutputTokens = 256 }, CancellationToken.None);

        Assert.Equal(256, handler.Requests.Single().Json.GetProperty("options").GetProperty("num_predict").GetInt32());
    }

    [Fact]
    public async Task Chat_StripsThinkBlockFromReply()
    {
        var handler = new StubHandler(_ => Reply("<think>reasoning</think>\n\nThe answer is 42."));

        var result = await Service(handler).CompleteAsync(Request(), CancellationToken.None);

        Assert.Equal("The answer is 42.", result.Text);
    }

    [Theory]
    [InlineData("<think>a</think>Hi", "Hi")]
    [InlineData("<think>a\nb</think>\n\nHi", "Hi")]
    [InlineData("Hi<think>x</think> there", "Hi there")]
    [InlineData("<think>a</think>One<think>b</think> two", "One two")]
    [InlineData("<think>never closed", "")]
    [InlineData("Answer<think>never closed", "Answer")]
    [InlineData("<think>فكرة</think>مرحبا بالعالم", "مرحبا بالعالم")]
    [InlineData("<think>تفكير\nطويل</think>\n\nالإجابة: ٤٢", "الإجابة: ٤٢")]
    [InlineData("plain answer", "plain answer")]
    [InlineData("", "")]
    public void ThinkBlockStripper_RemovesClosedUnclosedAndMultipleBlocks(string input, string expected)
    {
        Assert.Equal(expected, ThinkBlockStripper.Strip(input));
    }

    [Fact]
    public async Task Chat_ConcurrencyLimit_NeverExceedsMaxConcurrentChats()
    {
        var inFlight = 0;
        var maxObserved = 0;
        var handler = new StubHandler(async _ =>
        {
            var now = Interlocked.Increment(ref inFlight);
            int seen;
            while (now > (seen = Volatile.Read(ref maxObserved)) && Interlocked.CompareExchange(ref maxObserved, now, seen) != seen)
            {
            }

            await Task.Delay(100);
            Interlocked.Decrement(ref inFlight);
            return Reply("ok");
        });
        var service = Service(handler, OllamaTest.Options(o => o.MaxConcurrentChats = 2));

        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => service.CompleteAsync(Request(), CancellationToken.None)));

        Assert.Equal(5, handler.Calls);
        Assert.Equal(2, maxObserved);
    }

    [Fact]
    public async Task Chat_QueueWaitExceeded_ThrowsServiceBusy()
    {
        var release = new TaskCompletionSource();
        var handler = new StubHandler(async _ =>
        {
            await release.Task;
            return Reply("late");
        });
        var service = Service(handler, OllamaTest.Options(o =>
        {
            o.MaxConcurrentChats = 1;
            o.QueueWaitSeconds = 1;
        }));
        var first = service.CompleteAsync(Request(), CancellationToken.None);

        await Assert.ThrowsAsync<ServiceBusyException>(() => service.CompleteAsync(Request(), CancellationToken.None));

        release.SetResult();
        Assert.Equal("late", (await first).Text);
        Assert.Equal(1, handler.Calls); // the rejected call never reached Ollama
    }

    [Fact]
    public async Task Chat_SlotIsReleased_WhenCallFails()
    {
        var handler = new StubHandler(r => r.Number <= 1 ? OllamaTest.Json(500, "{}") : Reply("recovered"));
        var service = Service(handler, OllamaTest.Options(o => o.MaxConcurrentChats = 1));

        await Assert.ThrowsAsync<DependencyUnavailableException>(() => service.CompleteAsync(Request(), CancellationToken.None));
        var result = await service.CompleteAsync(Request(), CancellationToken.None);

        Assert.Equal("recovered", result.Text);
    }

    [Fact]
    public async Task Chat_Unavailable_UsesChatUnavailableCode()
    {
        var handler = new StubHandler((Func<StubRequest, HttpResponseMessage>)(_ => throw new HttpRequestException("refused")));

        var ex = await Assert.ThrowsAsync<DependencyUnavailableException>(() => Service(handler).CompleteAsync(Request(), CancellationToken.None));

        Assert.Equal("chat_unavailable", ex.Code);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Chat_ServerError_IsSentOnce()
    {
        // A retried multi-minute chat would push one answer past the proxy timeout (see scripts/nginx-config.test.mjs).
        var handler = new StubHandler(_ => OllamaTest.Json(503, "{}"));

        var ex = await Assert.ThrowsAsync<DependencyUnavailableException>(() => Service(handler).CompleteAsync(Request(), CancellationToken.None));

        Assert.Equal("chat_unavailable", ex.Code);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Chat_Timeout_IsNotRetried_AndThrowsTimeout()
    {
        var handler = new StubHandler((Func<StubRequest, HttpResponseMessage>)(_ => throw new TaskCanceledException("timed out")));

        var ex = await Assert.ThrowsAsync<DependencyUnavailableException>(() => Service(handler).CompleteAsync(Request(), CancellationToken.None));

        Assert.Equal("timeout", ex.Code);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task Chat_ResponseWithoutMessage_Throws_WithoutEchoingBody()
    {
        var handler = new StubHandler(_ => OllamaTest.Json(200, "{\"unexpected\":\"SECRET-BODY\"}"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Service(handler).CompleteAsync(Request(), CancellationToken.None));

        Assert.DoesNotContain("SECRET-BODY", ex.Message);
    }

    [Fact]
    public async Task Errors_NeverContainRequestOrResponseText()
    {
        const string marker = "SECRET-MARKER-77c1";
        var logger = new CapturingLogger<OllamaHttpClient>();
        var options = OllamaTest.Options();

        foreach (var status in new[] { 500, 400, 404, 200 })
        {
            var handler = new StubHandler(_ => OllamaTest.Json(status, "{\"error\":\"" + marker + "\"}"));
            var service = new OllamaChatCompletionService(OllamaTest.Http(handler, options, logger), options);

            var ex = await Record.ExceptionAsync(() => service.CompleteAsync(Request(marker), CancellationToken.None));

            Assert.NotNull(ex);
            Assert.DoesNotContain(marker, ex.ToString());
        }

        Assert.NotEmpty(logger.Messages);
        Assert.DoesNotContain(logger.Messages, m => m.Contains(marker, StringComparison.Ordinal));
    }
}
