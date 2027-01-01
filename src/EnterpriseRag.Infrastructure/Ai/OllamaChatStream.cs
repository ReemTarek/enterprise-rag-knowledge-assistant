using System.Runtime.CompilerServices;
using System.Text.Json;
using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Infrastructure.Ai;

/// <summary>
/// One streaming chat call over Ollama <c>POST /api/chat</c> (<c>stream:true</c>, NDJSON). Created by
/// <see cref="OllamaChatCompletionService.OpenStreamAsync"/> after the chat slot is taken: nothing is sent until the first
/// <see cref="ReadAsync"/>. Two deadlines end it with <c>timeout</c>: the total one (<see cref="OllamaOptions.TimeoutSeconds"/>, counted from
/// construction, so the wait between open and first read counts) and the idle one (<see cref="OllamaOptions.ChatIdleTimeoutSeconds"/> without a
/// line from the model, measured from the moment the response headers arrive, so connecting and a cold model load fall under the total deadline
/// only; time the consumer spends between pieces does not count). The request is sent once. Disposing aborts the HTTP call and
/// releases the slot, once. No request or response text ever reaches an exception message or a log.
/// </summary>
internal sealed class OllamaChatStream : IChatStream
{
    private readonly OllamaHttpClient _client;
    private readonly OllamaChatRequest _body;
    private readonly TimeSpan _idleTimeout;
    private readonly Action _release;
    private readonly CancellationTokenSource _aborted = new();
    private readonly CancellationTokenSource _deadline = new();
    private int _disposed;
    private int _reading;
    private Stream? _response;

    public OllamaChatStream(OllamaHttpClient client, OllamaChatRequest body, OllamaOptions options, Action release)
    {
        _client = client;
        _body = body;
        _release = release;
        _idleTimeout = TimeSpan.FromSeconds(options.ChatIdleTimeoutSeconds);
        _deadline.CancelAfter(TimeSpan.FromSeconds(options.TimeoutSeconds));
    }

    public async IAsyncEnumerable<string> ReadAsync([EnumeratorCancellation] CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) == 1)
        {
            throw new OperationCanceledException();
        }

        if (Interlocked.Exchange(ref _reading, 1) == 1)
        {
            throw new InvalidOperationException("A chat stream can be read once.");
        }

        var linked = LinkedToken(ct);
        CancellationTokenSource? idle = null;
        IAsyncEnumerator<OllamaChatResponse?>? lines = null;
        try
        {
            var stripper = new StreamingThinkStripper();
            var done = false;

            // Connecting and waiting for the response headers (a cold model load) are bounded by the total deadline only; the idle timer
            // starts once the model has answered, because "idle" means silence between chunks.
            var response = await Guarded(() => _client.OpenStreamAsync("api/chat", _body, FailureReasonCodes.ChatUnavailable, linked.Token), ct);
            Interlocked.Exchange(ref _response, response);
            if (Volatile.Read(ref _disposed) == 1)
            {
                response.Dispose(); // DisposeAsync ran while the headers were on their way and did not see the response
                throw new OperationCanceledException();
            }

            idle = CancellationTokenSource.CreateLinkedTokenSource(linked.Token);
            var token = idle.Token;
            lines = JsonSerializer.DeserializeAsyncEnumerable<OllamaChatResponse>(response, topLevelValues: true, ReadOptions, token)
                .GetAsyncEnumerator(token);

            while (!done)
            {
                idle.CancelAfter(_idleTimeout);
                var has = await Guarded(async () => await lines.MoveNextAsync(), ct);
                idle.CancelAfter(Timeout.InfiniteTimeSpan); // the consumer's time is not the model's silence
                if (!has)
                {
                    throw new DependencyUnavailableException(FailureReasonCodes.ChatUnavailable); // the body ended without done:true
                }

                var line = lines.Current ?? throw new InvalidOperationException(FailureReasonCodes.AiResponseInvalid);
                if (line.Message?.Content is { Length: > 0 } content)
                {
                    var piece = stripper.Push(content);
                    if (piece.Length > 0)
                    {
                        yield return piece;
                    }
                }
                else if (line.Message is null && !line.Done)
                {
                    throw new InvalidOperationException(FailureReasonCodes.AiResponseInvalid); // for example an {"error":...} line
                }

                done = line.Done;
            }

            var rest = stripper.Complete();
            if (rest.Length > 0)
            {
                yield return rest;
            }
        }
        finally
        {
            if (lines is not null)
            {
                await lines.DisposeAsync();
            }

            idle?.Dispose();
            linked?.Dispose();
        }
    }

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return ValueTask.CompletedTask;
        }

        try
        {
            _aborted.Cancel(); // ends a read that is waiting on the model
            _deadline.Cancel();
            Volatile.Read(ref _response)?.Dispose();
            _aborted.Dispose();
            _deadline.Dispose();
        }
        finally
        {
            _release();
        }

        return ValueTask.CompletedTask;
    }

    private CancellationTokenSource LinkedToken(CancellationToken ct)
    {
        try
        {
            return CancellationTokenSource.CreateLinkedTokenSource(ct, _aborted.Token, _deadline.Token);
        }
        catch (ObjectDisposedException)
        {
            throw new OperationCanceledException(); // disposed between the check above and here
        }
    }

    private static readonly JsonSerializerOptions ReadOptions = new() { PropertyNameCaseInsensitive = true };

    /// <summary>
    /// Runs one step of the read and maps what can go wrong to the stable failures of the port: the caller's cancellation and an abort by
    /// <see cref="DisposeAsync"/> stay cancellations; either deadline is <c>timeout</c>; a broken connection is <c>chat_unavailable</c>; text that is
    /// not the expected JSON is <c>ai_response_invalid</c> (the parser's own message is dropped: it can quote the input).
    /// </summary>
    private async Task<T> Guarded<T>(Func<Task<T>> step, CancellationToken ct)
    {
        try
        {
            return await step();
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _aborted.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            throw new DependencyUnavailableException(FailureReasonCodes.Timeout);
        }
        catch (JsonException)
        {
            throw new InvalidOperationException(FailureReasonCodes.AiResponseInvalid);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException)
        {
            throw new DependencyUnavailableException(FailureReasonCodes.ChatUnavailable, ex);
        }
    }
}
