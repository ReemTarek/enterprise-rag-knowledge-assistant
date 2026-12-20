using System.Text.Json;
using EnterpriseRag.Infrastructure.Ai;
using EnterpriseRag.Shared.Options;
using Microsoft.Extensions.Logging;

namespace EnterpriseRag.Infrastructure.Tests.Ai;

/// <summary>Scripted <see cref="HttpMessageHandler"/>: records each request (path and body) and answers via a delegate.</summary>
internal sealed class StubHandler(Func<StubRequest, Task<HttpResponseMessage>> respond) : HttpMessageHandler
{
    private int _calls;

    public int Calls => Volatile.Read(ref _calls);

    public List<StubRequest> Requests { get; } = [];

    public StubHandler(Func<StubRequest, HttpResponseMessage> respond)
        : this(r => Task.FromResult(respond(r)))
    {
    }

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
        var stub = new StubRequest(request.Method.Method, request.RequestUri!.AbsolutePath, body, Interlocked.Increment(ref _calls), cancellationToken, request.RequestUri.Query);
        lock (Requests)
        {
            Requests.Add(stub);
        }

        return await respond(stub);
    }
}

internal sealed record StubRequest(string Method, string Path, string Body, int Number, CancellationToken CancellationToken = default, string Query = "")
{
    public JsonElement Json => JsonDocument.Parse(Body).RootElement;
}

internal sealed class CapturingLogger<T> : ILogger<T>
{
    public List<string> Messages { get; } = [];

    public IDisposable? BeginScope<TState>(TState state)
        where TState : notnull => null;

    public bool IsEnabled(LogLevel logLevel) => true;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
    {
        lock (Messages)
        {
            Messages.Add(formatter(state, exception) + (exception is null ? string.Empty : " | " + exception));
        }
    }
}

internal static class OllamaTest
{
    public static OllamaOptions Options(Action<OllamaOptions>? configure = null)
    {
        var options = new OllamaOptions
        {
            BaseUrl = "http://ollama.test",
            EmbeddingModel = "bge-m3",
            EmbeddingDimensions = 4,
            ChatModel = "qwen3:8b",
            TimeoutSeconds = 30,
        };
        configure?.Invoke(options);
        return options;
    }

    /// <summary>Builds the shared HTTP helper over a stub with no real backoff delay.</summary>
    public static OllamaHttpClient Http(HttpMessageHandler handler, OllamaOptions options, ILogger<OllamaHttpClient>? logger = null) =>
        new(new HttpClient(handler) { BaseAddress = new Uri(options.BaseUrl), Timeout = Timeout.InfiniteTimeSpan },
            options,
            logger ?? new CapturingLogger<OllamaHttpClient>(),
            (_, _) => Task.CompletedTask);

    public static HttpResponseMessage Json(int status, string json) => new((System.Net.HttpStatusCode)status)
    {
        Content = new StringContent(json, System.Text.Encoding.UTF8, "application/json"),
    };
}
