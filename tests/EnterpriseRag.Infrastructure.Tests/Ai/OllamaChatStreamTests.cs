using System.Text;
using System.Text.Json;
using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Infrastructure.Ai;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Infrastructure.Tests.Ai;

/// <summary>A response body that hands out scripted byte chunks and then ends, or blocks until its read is cancelled.</summary>
internal sealed class ChunkedStream(IEnumerable<byte[]> chunks, bool blockAtEnd = false) : Stream
{
    private readonly Queue<byte[]> _chunks = new(chunks);
    private byte[] _current = [];
    private int _offset;

    public bool Disposed { get; private set; }

    public bool ReadWasCancelled { get; private set; }

    public override bool CanRead => true;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested(); // like a socket: a read that starts on a cancelled token fails even when data is waiting
        if (_offset >= _current.Length)
        {
            if (_chunks.Count == 0)
            {
                if (!blockAtEnd)
                {
                    return 0;
                }

                try
                {
                    await Task.Delay(Timeout.Infinite, cancellationToken);
                }
                catch (OperationCanceledException)
                {
                    ReadWasCancelled = true;
                    throw;
                }
            }

            _current = _chunks.Dequeue();
            _offset = 0;
        }

        var count = Math.Min(buffer.Length, _current.Length - _offset);
        _current.AsMemory(_offset, count).CopyTo(buffer);
        _offset += count;
        return count;
    }

    public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        Disposed = true;
        base.Dispose(disposing);
    }
}

public sealed class OllamaChatStreamTests
{
    private static string Line(string content, bool done = false) =>
        JsonSerializer.Serialize(new { model = "qwen3:8b", message = new { role = "assistant", content }, done }) + "\n";

    private static HttpResponseMessage Ndjson(Stream body) => new(System.Net.HttpStatusCode.OK)
    {
        Content = new StreamContent(body),
    };

    private static HttpResponseMessage Ndjson(params string[] lines) =>
        Ndjson(new ChunkedStream([Encoding.UTF8.GetBytes(string.Concat(lines))]));

    private static ChatCompletionRequest Request(string user = "question") =>
        new([new PromptMessage(PromptRole.System, "be brief"), new PromptMessage(PromptRole.User, user)]);

    private static OllamaChatCompletionService Service(StubHandler handler, OllamaOptions? options = null)
    {
        options ??= OllamaTest.Options();
        return new OllamaChatCompletionService(OllamaTest.Http(handler, options), options);
    }

    private static async Task<List<string>> ReadAllAsync(IChatStream stream, CancellationToken ct = default)
    {
        var pieces = new List<string>();
        await foreach (var piece in stream.ReadAsync(ct))
        {
            pieces.Add(piece);
        }

        return pieces;
    }

    [Fact]
    public async Task ChatStream_SendsStreamTrueThinkFalseNumCtxKeepAliveAndNumPredict()
    {
        var handler = new StubHandler(_ => Ndjson(Line("Hi"), Line(string.Empty, done: true)));
        await using var stream = await Service(handler).OpenStreamAsync(Request() with { MaxOutputTokens = 700 }, CancellationToken.None);

        await ReadAllAsync(stream);

        var sent = Assert.Single(handler.Requests);
        Assert.Equal("/api/chat", sent.Path);
        var json = sent.Json;
        Assert.True(json.GetProperty("stream").GetBoolean());
        Assert.False(json.GetProperty("think").GetBoolean());
        Assert.Equal("qwen3:8b", json.GetProperty("model").GetString());
        Assert.Equal(6144, json.GetProperty("options").GetProperty("num_ctx").GetInt32());
        Assert.Equal(700, json.GetProperty("options").GetProperty("num_predict").GetInt32());
        Assert.Equal("30m", json.GetProperty("keep_alive").GetString());
        Assert.Equal("question", json.GetProperty("messages")[1].GetProperty("content").GetString());
    }

    [Fact]
    public async Task ChatStream_YieldsPiecesInOrder_WhenAJsonLineIsSplitAcrossReads()
    {
        var bytes = Encoding.UTF8.GetBytes(Line("مرحبا") + Line(" wor") + Line("ld") + Line(string.Empty, done: true));
        var chunks = Enumerable.Range(0, (bytes.Length + 6) / 7).Select(i => bytes.Skip(i * 7).Take(7).ToArray()).ToList();
        var handler = new StubHandler(_ => Ndjson(new ChunkedStream(chunks)));
        await using var stream = await Service(handler).OpenStreamAsync(Request(), CancellationToken.None);

        var pieces = await ReadAllAsync(stream);

        Assert.Equal(["مرحبا", " wor", "ld"], pieces);
    }

    [Fact]
    public async Task ChatStream_StopsAtDone_AndStripsThinkPiecesSplitOverLines()
    {
        var handler = new StubHandler(_ => Ndjson(
            Line("<thi"), Line("nk>secret plan</th"), Line("ink>\n\nAnswer"), Line(" [1]."), Line(string.Empty, done: true), Line("after done")));
        await using var stream = await Service(handler).OpenStreamAsync(Request(), CancellationToken.None);

        var pieces = await ReadAllAsync(stream);

        Assert.Equal("Answer [1].", string.Concat(pieces));
        Assert.DoesNotContain(pieces, p => p.Contains("secret", StringComparison.Ordinal) || p.Contains('<'));
    }

    [Fact]
    public async Task OpenStream_SendsNoHttpRequestUntilTheFirstRead()
    {
        var handler = new StubHandler(_ => Ndjson(Line("Hi"), Line(string.Empty, done: true)));

        await using var stream = await Service(handler).OpenStreamAsync(Request(), CancellationToken.None);
        Assert.Equal(0, handler.Calls);

        await ReadAllAsync(stream);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task OpenStream_HoldsTheSlotUntilDisposed()
    {
        var handler = new StubHandler(_ => Ndjson(Line("Hi"), Line(string.Empty, done: true)));
        var service = Service(handler, OllamaTest.Options(o =>
        {
            o.MaxConcurrentChats = 1;
            o.QueueWaitSeconds = 1;
        }));
        var first = await service.OpenStreamAsync(Request(), CancellationToken.None);

        await Assert.ThrowsAsync<ServiceBusyException>(() => service.OpenStreamAsync(Request(), CancellationToken.None));
        await ReadAllAsync(first); // reading to the end does not free the slot; only disposing does
        await Assert.ThrowsAsync<ServiceBusyException>(() => service.OpenStreamAsync(Request(), CancellationToken.None));
        await first.DisposeAsync();
        await first.DisposeAsync(); // idempotent: must not release a second permit
        await using var second = await service.OpenStreamAsync(Request(), CancellationToken.None);

        await Assert.ThrowsAsync<ServiceBusyException>(() => service.OpenStreamAsync(Request(), CancellationToken.None));
    }

    [Fact]
    public async Task ChatStream_DisposedMidStream_AbortsTheRequestAndReleasesTheSlot()
    {
        var body = new ChunkedStream([Encoding.UTF8.GetBytes(Line("first"))], blockAtEnd: true);
        var handler = new StubHandler(_ => Ndjson(body));
        var service = Service(handler, OllamaTest.Options(o =>
        {
            o.MaxConcurrentChats = 1;
            o.QueueWaitSeconds = 1;
        }));
        var stream = await service.OpenStreamAsync(Request(), CancellationToken.None);
        await using var enumerator = stream.ReadAsync(CancellationToken.None).GetAsyncEnumerator();
        Assert.True(await enumerator.MoveNextAsync());
        Assert.Equal("first", enumerator.Current);
        var pending = enumerator.MoveNextAsync().AsTask(); // blocked: the model is silent

        await stream.DisposeAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.True(body.Disposed);
        Assert.True(body.ReadWasCancelled);
        await using var again = await service.OpenStreamAsync(Request(), CancellationToken.None); // the slot is free at once
    }

    [Fact]
    public async Task ChatStream_CallerCancellation_ThrowsOperationCanceled_AndReleasesTheSlot()
    {
        var body = new ChunkedStream([Encoding.UTF8.GetBytes(Line("first"))], blockAtEnd: true);
        var handler = new StubHandler(_ => Ndjson(body));
        var service = Service(handler, OllamaTest.Options(o =>
        {
            o.MaxConcurrentChats = 1;
            o.QueueWaitSeconds = 1;
        }));
        var stream = await service.OpenStreamAsync(Request(), CancellationToken.None);
        using var cts = new CancellationTokenSource();
        await using var enumerator = stream.ReadAsync(cts.Token).GetAsyncEnumerator(cts.Token);
        Assert.True(await enumerator.MoveNextAsync());
        var pending = enumerator.MoveNextAsync().AsTask();

        await cts.CancelAsync();

        var ex = await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.IsNotType<DependencyUnavailableException>(ex);
        await stream.DisposeAsync();
        await using var again = await service.OpenStreamAsync(Request(), CancellationToken.None);
    }

    [Fact]
    public async Task ChatStream_ServerError_IsSentOnce_AndMapsToChatUnavailable()
    {
        var handler = new StubHandler(_ => OllamaTest.Json(503, "{}"));
        await using var stream = await Service(handler).OpenStreamAsync(Request(), CancellationToken.None);

        var ex = await Assert.ThrowsAsync<DependencyUnavailableException>(() => ReadAllAsync(stream));

        Assert.Equal("chat_unavailable", ex.Code);
        Assert.Equal(1, handler.Calls);
    }

    [Theory]
    [InlineData(400, "ai_request_rejected")]
    public async Task ChatStream_ClientError_IsRejected(int status, string code)
    {
        var handler = new StubHandler(_ => OllamaTest.Json(status, "{}"));
        await using var stream = await Service(handler).OpenStreamAsync(Request(), CancellationToken.None);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAllAsync(stream));

        Assert.Equal(code, ex.Message);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task ChatStream_MissingModel404_IsChatUnavailable()
    {
        var handler = new StubHandler(_ => OllamaTest.Json(404, "{}"));
        await using var stream = await Service(handler).OpenStreamAsync(Request(), CancellationToken.None);

        var ex = await Assert.ThrowsAsync<DependencyUnavailableException>(() => ReadAllAsync(stream));

        Assert.Equal("chat_unavailable", ex.Code);
    }

    [Fact]
    public async Task ChatStream_ConnectionFailure_IsSentOnce_AndMapsToChatUnavailable()
    {
        var handler = new StubHandler((Func<StubRequest, HttpResponseMessage>)(_ => throw new HttpRequestException("refused")));
        await using var stream = await Service(handler).OpenStreamAsync(Request(), CancellationToken.None);

        var ex = await Assert.ThrowsAsync<DependencyUnavailableException>(() => ReadAllAsync(stream));

        Assert.Equal("chat_unavailable", ex.Code);
        Assert.Equal(1, handler.Calls);
    }

    [Fact]
    public async Task ChatStream_EndsWithoutDone_IsChatUnavailable()
    {
        var handler = new StubHandler(_ => Ndjson(Line("half an ans")));
        await using var stream = await Service(handler).OpenStreamAsync(Request(), CancellationToken.None);

        var ex = await Assert.ThrowsAsync<DependencyUnavailableException>(() => ReadAllAsync(stream));

        Assert.Equal("chat_unavailable", ex.Code);
    }

    [Fact]
    public async Task ChatStream_ConnectionDropsMidStream_IsChatUnavailable()
    {
        var handler = new StubHandler(_ => Ndjson(new DroppingStream(Encoding.UTF8.GetBytes(Line("first")))));
        await using var stream = await Service(handler).OpenStreamAsync(Request(), CancellationToken.None);
        await using var enumerator = stream.ReadAsync(CancellationToken.None).GetAsyncEnumerator();
        Assert.True(await enumerator.MoveNextAsync());

        var ex = await Assert.ThrowsAsync<DependencyUnavailableException>(async () => await enumerator.MoveNextAsync());

        Assert.Equal("chat_unavailable", ex.Code);
    }

    [Fact]
    public async Task ChatStream_IdleLongerThanTheIdleTimeout_ThrowsTimeoutCode()
    {
        var body = new ChunkedStream([Encoding.UTF8.GetBytes(Line("first"))], blockAtEnd: true);
        var handler = new StubHandler(_ => Ndjson(body));
        var service = Service(handler, OllamaTest.Options(o =>
        {
            o.TimeoutSeconds = 60;
            o.ChatIdleTimeoutSeconds = 1;
        }));
        await using var stream = await service.OpenStreamAsync(Request(), CancellationToken.None);
        await using var enumerator = stream.ReadAsync(CancellationToken.None).GetAsyncEnumerator();
        Assert.True(await enumerator.MoveNextAsync());

        var started = DateTime.UtcNow;
        var ex = await Assert.ThrowsAsync<DependencyUnavailableException>(async () => await enumerator.MoveNextAsync());

        Assert.Equal("timeout", ex.Code);
        Assert.InRange(DateTime.UtcNow - started, TimeSpan.FromMilliseconds(800), TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ChatStream_SlowConsumer_IsNotCountedAsIdle()
    {
        // One chunk per line: the read that follows the consumer's pause has to fetch the next chunk, so it sees a token that is cancelled
        // if the idle timer kept running while the consumer was busy.
        var chunks = new[] { Line("a"), Line("b"), Line(string.Empty, done: true) }.Select(Encoding.UTF8.GetBytes).ToList();
        var handler = new StubHandler(_ => Ndjson(new ChunkedStream(chunks)));
        var service = Service(handler, OllamaTest.Options(o =>
        {
            o.TimeoutSeconds = 60;
            o.ChatIdleTimeoutSeconds = 1;
        }));
        await using var stream = await service.OpenStreamAsync(Request(), CancellationToken.None);
        var pieces = new List<string>();

        await foreach (var piece in stream.ReadAsync(CancellationToken.None))
        {
            pieces.Add(piece);
            await Task.Delay(1300); // the consumer (saving, writing to a slow client) is slow, the model is not
        }

        Assert.Equal(["a", "b"], pieces);
    }

    [Fact]
    public async Task ChatStream_SlowResponseHeaders_AreNotCountedAsIdle_OnlyTheTotalDeadlineBoundsThem()
    {
        var handler = new StubHandler(async r =>
        {
            await Task.Delay(1500, r.CancellationToken); // a cold model load: headers arrive after longer than the 1 s idle timeout
            return Ndjson(Line("Hi"), Line(string.Empty, done: true));
        });
        var service = Service(handler, OllamaTest.Options(o =>
        {
            o.TimeoutSeconds = 60;
            o.ChatIdleTimeoutSeconds = 1;
        }));
        await using var stream = await service.OpenStreamAsync(Request(), CancellationToken.None);

        var pieces = await ReadAllAsync(stream);

        Assert.Equal(["Hi"], pieces);
    }

    [Fact]
    public async Task ChatStream_ResponseHeadersLongerThanTheTotalDeadline_AreATimeout()
    {
        var handler = new StubHandler(async r =>
        {
            await Task.Delay(TimeSpan.FromSeconds(30), r.CancellationToken);
            return Ndjson(Line("Hi"), Line(string.Empty, done: true));
        });
        var service = Service(handler, OllamaTest.Options(o =>
        {
            o.TimeoutSeconds = 1;
            o.ChatIdleTimeoutSeconds = 30;
        }));
        await using var stream = await service.OpenStreamAsync(Request(), CancellationToken.None);

        var started = DateTime.UtcNow;
        var ex = await Assert.ThrowsAsync<DependencyUnavailableException>(() => ReadAllAsync(stream));

        Assert.Equal("timeout", ex.Code);
        Assert.InRange(DateTime.UtcNow - started, TimeSpan.Zero, TimeSpan.FromSeconds(10));
    }

    [Fact]
    public async Task ChatStream_InvalidJson_IsAiResponseInvalid_WithoutChainingTheParserException()
    {
        const string marker = "SECRETMARKER77c1";
        var handler = new StubHandler(_ => Ndjson("{\"message\":{\"content\":\"x\"},\"done\":" + marker + "}\n"));
        await using var stream = await Service(handler).OpenStreamAsync(Request(marker), CancellationToken.None);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAllAsync(stream));

        Assert.Equal("ai_response_invalid", ex.Message);
        Assert.Null(ex.InnerException); // the parser's message can quote the input
        Assert.DoesNotContain(marker, ex.ToString());
    }

    [Theory]
    [InlineData("{\"model\":\"qwen3:8b\"}\n")] // neither a message nor done
    [InlineData("{\"error\":\"model failed\"}\n")]
    [InlineData("null\n")]
    public async Task ChatStream_LineWithNeitherMessageNorDone_IsAiResponseInvalid(string line)
    {
        var handler = new StubHandler(_ => Ndjson(line, Line("later", done: true)));
        await using var stream = await Service(handler).OpenStreamAsync(Request(), CancellationToken.None);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => ReadAllAsync(stream));

        Assert.Equal("ai_response_invalid", ex.Message);
        Assert.Null(ex.InnerException);
    }

    [Fact]
    public async Task ChatStream_DisposedWhileTheResponseHeadersAreOnTheirWay_DisposesTheResponse()
    {
        var body = new ChunkedStream([Encoding.UTF8.GetBytes(Line("Hi"))], blockAtEnd: true);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var handler = new StubHandler(async _ =>
        {
            await release.Task;
            return Ndjson(body);
        });
        var service = Service(handler);
        var stream = await service.OpenStreamAsync(Request(), CancellationToken.None);
        var pending = ReadAllAsync(stream);
        while (handler.Calls == 0)
        {
            await Task.Delay(10);
        }

        await stream.DisposeAsync(); // before the response is assigned
        release.SetResult();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        Assert.True(body.Disposed);
    }

    [Fact]
    public async Task ChatStream_TotalDeadline_IsCountedFromOpen_NotFromTheFirstRead()
    {
        var handler = new StubHandler(_ => Ndjson(Line("Hi"), Line(string.Empty, done: true)));
        var service = Service(handler, OllamaTest.Options(o => o.TimeoutSeconds = 1));
        await using var stream = await service.OpenStreamAsync(Request(), CancellationToken.None);

        await Task.Delay(1200);
        var ex = await Assert.ThrowsAsync<DependencyUnavailableException>(() => ReadAllAsync(stream));

        Assert.Equal("timeout", ex.Code);
    }

    [Fact]
    public async Task ChatStream_TotalDeadline_EndsALongStreamEvenWhileLinesKeepArriving()
    {
        var body = new ChunkedStream([Encoding.UTF8.GetBytes(Line("first"))], blockAtEnd: true);
        var handler = new StubHandler(_ => Ndjson(body));
        var service = Service(handler, OllamaTest.Options(o =>
        {
            o.TimeoutSeconds = 1;
            o.ChatIdleTimeoutSeconds = 30;
        }));
        await using var stream = await service.OpenStreamAsync(Request(), CancellationToken.None);

        var started = DateTime.UtcNow;
        var ex = await Assert.ThrowsAsync<DependencyUnavailableException>(() => ReadAllAsync(stream));

        Assert.Equal("timeout", ex.Code);
        Assert.InRange(DateTime.UtcNow - started, TimeSpan.Zero, TimeSpan.FromSeconds(10)); // the 1 s total deadline, not the 30 s idle one
    }

    [Fact]
    public async Task ChatStream_Errors_NeverContainRequestOrResponseText()
    {
        const string marker = "SECRET-MARKER-77c1";
        var logger = new CapturingLogger<OllamaHttpClient>();
        var options = OllamaTest.Options();

        foreach (var response in new Func<HttpResponseMessage>[]
        {
            () => OllamaTest.Json(500, "{\"error\":\"" + marker + "\"}"),
            () => OllamaTest.Json(400, "{\"error\":\"" + marker + "\"}"),
            () => OllamaTest.Json(404, "{\"error\":\"" + marker + "\"}"),
            () => Ndjson(marker + " not json\n"),
            () => Ndjson("{\"error\":\"" + marker + "\"}\n"),
            () => Ndjson(Line(marker)),
        })
        {
            var handler = new StubHandler(_ => response());
            var service = new OllamaChatCompletionService(OllamaTest.Http(handler, options, logger), options);
            await using var stream = await service.OpenStreamAsync(Request(marker), CancellationToken.None);

            var ex = await Record.ExceptionAsync(() => ReadAllAsync(stream));

            Assert.NotNull(ex);
            Assert.DoesNotContain(marker, ex.ToString());
        }

        Assert.NotEmpty(logger.Messages);
        Assert.DoesNotContain(logger.Messages, m => m.Contains(marker, StringComparison.Ordinal));
    }

    [Fact]
    public void OllamaOptions_ChatIdleTimeoutSeconds_DefaultsTo60()
    {
        Assert.Equal(60, new OllamaOptions().ChatIdleTimeoutSeconds);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    [InlineData(600, true)]
    [InlineData(601, false)]
    public void OllamaOptions_ChatIdleTimeoutSeconds_IsRangeChecked(int value, bool valid)
    {
        var options = new OllamaOptions { EmbeddingDimensions = 4, ChatIdleTimeoutSeconds = value };

        var results = new List<System.ComponentModel.DataAnnotations.ValidationResult>();
        var ok = System.ComponentModel.DataAnnotations.Validator.TryValidateObject(
            options, new System.ComponentModel.DataAnnotations.ValidationContext(options), results, validateAllProperties: true);

        Assert.Equal(valid, ok);
    }

    /// <summary>Hands out its bytes, then fails the next read like a connection reset.</summary>
    private sealed class DroppingStream(byte[] bytes) : Stream
    {
        private int _offset;

        public override bool CanRead => true;

        public override bool CanSeek => false;

        public override bool CanWrite => false;

        public override long Length => throw new NotSupportedException();

        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_offset >= bytes.Length)
            {
                throw new IOException("connection reset");
            }

            var count = Math.Min(buffer.Length, bytes.Length - _offset);
            bytes.AsMemory(_offset, count).CopyTo(buffer);
            _offset += count;
            return ValueTask.FromResult(count);
        }

        public override int Read(byte[] buffer, int offset, int count) => ReadAsync(buffer.AsMemory(offset, count)).AsTask().GetAwaiter().GetResult();

        public override void Flush()
        {
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

        public override void SetLength(long value) => throw new NotSupportedException();

        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
