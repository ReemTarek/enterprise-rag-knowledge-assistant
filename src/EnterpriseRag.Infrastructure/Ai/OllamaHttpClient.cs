using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Shared.Options;
using Microsoft.Extensions.Logging;

namespace EnterpriseRag.Infrastructure.Ai;

/// <summary>
/// The one place that talks HTTP to Ollama: JSON in and out, a per-attempt timeout (<see cref="OllamaOptions.TimeoutSeconds"/>),
/// bounded retries of transient failures (connection refused, timeout, 5xx/429/408; 3 attempts, 200 ms x 2^n backoff) and
/// error mapping. It never logs or throws request or response bodies: only status codes, attempt numbers and codes.
/// </summary>
public sealed class OllamaHttpClient(
    HttpClient http,
    OllamaOptions options,
    ILogger<OllamaHttpClient> logger,
    Func<TimeSpan, CancellationToken, Task>? delay = null)
{
    public const int MaxAttempts = 3;
    private static readonly TimeSpan BaseBackoff = TimeSpan.FromMilliseconds(200);
    private static readonly TimeSpan TagsTimeout = TimeSpan.FromSeconds(5);

    private static readonly JsonSerializerOptions Json = new()
    {
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        PropertyNameCaseInsensitive = true,
    };

    private readonly Func<TimeSpan, CancellationToken, Task> _delay = delay ?? Task.Delay;

    /// <param name="unavailableCode">Code of the <see cref="DependencyUnavailableException"/> for connection, 5xx and 404 failures.</param>
    /// <param name="retryTimeouts">Whether a timed-out attempt is retried (embeddings yes; a long chat call no).</param>
    /// <param name="attemptTimeout">Per-attempt timeout; defaults to <see cref="OllamaOptions.TimeoutSeconds"/>.</param>
    /// <param name="maxAttempts">Total attempts (1 = no retry); defaults to <see cref="MaxAttempts"/>.</param>
    /// <exception cref="DependencyUnavailableException">Unreachable, timed out, failing or the model is missing.</exception>
    /// <exception cref="InvalidOperationException">The request was rejected (4xx) or the response is unusable.</exception>
    public async Task<TResponse> PostAsync<TRequest, TResponse>(
        string path, TRequest body, string unavailableCode, bool retryTimeouts, CancellationToken ct,
        TimeSpan? attemptTimeout = null, int maxAttempts = MaxAttempts)
        where TResponse : class
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(body, Json);
        for (var attempt = 1; ; attempt++)
        {
            string reason;
            Exception? inner = null;
            var timedOut = false;
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(attemptTimeout ?? TimeSpan.FromSeconds(options.TimeoutSeconds));
                using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new ByteArrayContent(payload) };
                request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
                using var response = await http.SendAsync(request, cts.Token);
                var status = (int)response.StatusCode;
                if (response.IsSuccessStatusCode)
                {
                    await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
                    try
                    {
                        return await JsonSerializer.DeserializeAsync<TResponse>(stream, Json, cts.Token)
                            ?? throw new InvalidOperationException(FailureReasonCodes.AiResponseInvalid);
                    }
                    catch (JsonException)
                    {
                        throw new InvalidOperationException(FailureReasonCodes.AiResponseInvalid);
                    }
                }

                if (response.StatusCode == HttpStatusCode.NotFound)
                {
                    // Ollama answers 404 when the model is not pulled: a deployment problem, not a client error.
                    logger.LogWarning("Ollama reported a missing model or endpoint (HTTP 404)");
                    throw new DependencyUnavailableException(unavailableCode);
                }

                if (status is < 500 and not 429 and not 408)
                {
                    logger.LogWarning("Ollama rejected the request (HTTP {Status})", status);
                    throw new InvalidOperationException(FailureReasonCodes.AiRequestRejected);
                }

                reason = "http_" + status;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (OperationCanceledException)
            {
                timedOut = true;
                reason = "timeout";
            }
            catch (HttpRequestException ex)
            {
                reason = "connection";
                inner = ex;
            }
            catch (IOException ex)
            {
                // A connection reset or broken stream while sending or reading: transient, like a refused connection.
                reason = "connection";
                inner = ex;
            }

            var retry = attempt < maxAttempts && (!timedOut || retryTimeouts);
            logger.LogWarning("Ollama call failed ({Reason}), attempt {Attempt} of {MaxAttempts}{Retry}", reason, attempt, maxAttempts, retry ? ", retrying" : string.Empty);
            if (!retry)
            {
                throw new DependencyUnavailableException(timedOut ? FailureReasonCodes.Timeout : unavailableCode, inner);
            }

            await _delay(BaseBackoff * Math.Pow(2, attempt - 1), ct);
        }
    }

    /// <summary>
    /// Sends one request and returns the response body as a stream as soon as the headers arrive (<c>ResponseHeadersRead</c>). One try, no
    /// retry and no own timeout: the caller's token carries the deadlines. Status mapping and the no-body-echo rule are those of
    /// <see cref="PostAsync{TRequest,TResponse}"/>. Disposing the returned stream disposes the response and so aborts the call.
    /// </summary>
    /// <exception cref="DependencyUnavailableException">Unreachable, failing or the model is missing (<paramref name="unavailableCode"/>).</exception>
    /// <exception cref="InvalidOperationException">The request was rejected (4xx).</exception>
    public async Task<Stream> OpenStreamAsync<TRequest>(string path, TRequest body, string unavailableCode, CancellationToken ct)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(body, Json);
        HttpResponseMessage? response = null;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new ByteArrayContent(payload) };
            request.Content.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            response = await http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
            var status = (int)response.StatusCode;
            if (response.IsSuccessStatusCode)
            {
                var content = await response.Content.ReadAsStreamAsync(ct);
                var owned = new ResponseOwningStream(content, response);
                response = null; // the stream owns it now
                return owned;
            }

            if (response.StatusCode == HttpStatusCode.NotFound)
            {
                logger.LogWarning("Ollama reported a missing model or endpoint (HTTP 404)");
                throw new DependencyUnavailableException(unavailableCode);
            }

            if (status is < 500 and not 429 and not 408)
            {
                logger.LogWarning("Ollama rejected the request (HTTP {Status})", status);
                throw new InvalidOperationException(FailureReasonCodes.AiRequestRejected);
            }

            logger.LogWarning("Ollama call failed (http_{Status}), streaming request not repeated", status);
            throw new DependencyUnavailableException(unavailableCode);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning("Ollama call failed (timeout), streaming request not repeated");
            throw new DependencyUnavailableException(FailureReasonCodes.Timeout);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException)
        {
            logger.LogWarning("Ollama call failed (connection), streaming request not repeated");
            throw new DependencyUnavailableException(unavailableCode, ex);
        }
        finally
        {
            response?.Dispose();
        }
    }

    /// <summary>Names of the models the host has pulled (<c>GET /api/tags</c>), one short attempt.</summary>
    public async Task<IReadOnlyList<string>> GetModelNamesAsync(CancellationToken ct)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TagsTimeout);
        using var response = await http.GetAsync("api/tags", cts.Token);
        response.EnsureSuccessStatusCode();
        await using var stream = await response.Content.ReadAsStreamAsync(cts.Token);
        var tags = await JsonSerializer.DeserializeAsync<OllamaTagsResponse>(stream, Json, cts.Token);
        return tags?.Models?.Select(m => m.Name).Where(n => !string.IsNullOrEmpty(n)).ToList() ?? [];
    }
}

internal sealed record OllamaEmbedRequest(
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("input")] IReadOnlyList<string> Input,
    [property: JsonPropertyName("keep_alive")] object KeepAlive);

internal sealed record OllamaEmbedResponse([property: JsonPropertyName("embeddings")] float[][]? Embeddings);

internal sealed record OllamaChatMessage(
    [property: JsonPropertyName("role")] string Role,
    [property: JsonPropertyName("content")] string Content);

internal sealed record OllamaChatOptions(
    [property: JsonPropertyName("num_ctx")] int NumCtx,
    [property: JsonPropertyName("num_predict")] int? NumPredict);

internal sealed record OllamaChatRequest(
    [property: JsonPropertyName("model")] string Model,
    [property: JsonPropertyName("messages")] IReadOnlyList<OllamaChatMessage> Messages,
    [property: JsonPropertyName("stream")] bool Stream,
    [property: JsonPropertyName("think")] bool Think,
    [property: JsonPropertyName("options")] OllamaChatOptions Options,
    [property: JsonPropertyName("keep_alive")] object KeepAlive);

internal sealed record OllamaChatResponse(
    [property: JsonPropertyName("message")] OllamaChatMessage? Message,
    [property: JsonPropertyName("done")] bool Done = false);

internal sealed record OllamaTagsResponse([property: JsonPropertyName("models")] List<OllamaTagModel>? Models);

internal sealed record OllamaTagModel([property: JsonPropertyName("name")] string Name);

/// <summary>A response body that disposes its <see cref="HttpResponseMessage"/> with it, which closes the connection.</summary>
internal sealed class ResponseOwningStream(Stream inner, HttpResponseMessage response) : Stream
{
    public override bool CanRead => inner.CanRead;

    public override bool CanSeek => false;

    public override bool CanWrite => false;

    public override long Length => throw new NotSupportedException();

    public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }

    public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) => inner.ReadAsync(buffer, cancellationToken);

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) => inner.ReadAsync(buffer, offset, count, cancellationToken);

    public override int Read(byte[] buffer, int offset, int count) => inner.Read(buffer, offset, count);

    public override void Flush()
    {
    }

    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();

    public override void SetLength(long value) => throw new NotSupportedException();

    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
            response.Dispose();
        }

        base.Dispose(disposing);
    }
}
