using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Hosting;

namespace EnterpriseRag.API.IntegrationTests.Support;

/// <summary>A loopback stand-in for the Ollama host: only <c>GET /api/tags</c>, answering with the given pulled models.</summary>
public sealed class FakeOllamaServer : IAsyncDisposable
{
    private readonly WebApplication _app;

    public string BaseUrl { get; }

    private FakeOllamaServer(WebApplication app, string baseUrl)
    {
        _app = app;
        BaseUrl = baseUrl;
    }

    public static async Task<FakeOllamaServer> StartAsync(params string[] models)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        var app = builder.Build();
        app.MapGet("/api/tags", () => Results.Json(new { models = models.Select(name => new { name }).ToArray() }));
        await app.StartAsync();
        var address = app.Urls.First();
        return new FakeOllamaServer(app, address);
    }

    public async ValueTask DisposeAsync()
    {
        await _app.StopAsync();
        await _app.DisposeAsync();
    }
}
