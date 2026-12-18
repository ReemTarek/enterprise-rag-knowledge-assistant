using System.Net;
using System.Net.Http.Json;
using EnterpriseRag.API.IntegrationTests.Support;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseRag.API.IntegrationTests;

/// <summary>
/// Rate limits are per client IP. Behind a reverse proxy the peer is always the proxy, so the real client address must
/// come from X-Forwarded-For, but only when the immediate peer is a configured trusted proxy.
/// </summary>
[Collection(ApiDatabaseCollection.Name)]
public sealed class ForwardedHeadersTests(ApiDatabaseFixture db)
{
    private const string PeerHeader = "X-Test-Peer";
    private const string TrustedProxy = "10.1.2.3";

    private ApiFactory CreateFactory(bool enabled, params string[] trustedProxies)
    {
        var settings = new Dictionary<string, string?>
        {
            ["RateLimit:LoginPermitsPerMinute"] = "2",
            ["ForwardedHeaders:Enabled"] = enabled ? "true" : "false",
        };
        for (var i = 0; i < trustedProxies.Length; i++)
        {
            settings[$"ForwardedHeaders:KnownProxies:{i}"] = trustedProxies[i];
        }

        return new ApiFactory(connectionString: db.ConnectionString, settings: settings);
    }

    private static HttpClient CreateClient(ApiFactory factory) => factory
        .WithWebHostBuilder(b => b.ConfigureServices(s => s.AddTransient<IStartupFilter, FakePeerStartupFilter>()))
        .CreateClient(new Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactoryClientOptions { HandleCookies = false });

    private static async Task<HttpStatusCode> LoginAsync(HttpClient client, string peer, string? forwardedFor)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/auth/login")
        {
            Content = JsonContent.Create(new { email = "nobody@example.com", password = "Wrong-Password-123" }),
        };
        request.Headers.Add(PeerHeader, peer);
        if (forwardedFor is not null)
        {
            request.Headers.Add("X-Forwarded-For", forwardedFor);
        }

        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    [Fact]
    public async Task TrustedProxy_DistinctForwardedClients_UseSeparateBuckets()
    {
        await using var factory = CreateFactory(true, TrustedProxy);
        using var client = CreateClient(factory);

        // Client A exhausts its 2 permits...
        Assert.Equal(HttpStatusCode.Unauthorized, await LoginAsync(client, TrustedProxy, "203.0.113.10"));
        Assert.Equal(HttpStatusCode.Unauthorized, await LoginAsync(client, TrustedProxy, "203.0.113.10"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await LoginAsync(client, TrustedProxy, "203.0.113.10"));

        // ...while client B, behind the same proxy, still has its own.
        Assert.Equal(HttpStatusCode.Unauthorized, await LoginAsync(client, TrustedProxy, "203.0.113.11"));
    }

    [Fact]
    public async Task UntrustedPeer_SpoofedForwardedFor_IsIgnored_SameBucket()
    {
        await using var factory = CreateFactory(true, TrustedProxy);
        using var client = CreateClient(factory);

        Assert.Equal(HttpStatusCode.Unauthorized, await LoginAsync(client, "198.51.100.7", "203.0.113.20"));
        Assert.Equal(HttpStatusCode.Unauthorized, await LoginAsync(client, "198.51.100.7", "203.0.113.21"));
        // Rotating the spoofed header does not buy a new bucket.
        Assert.Equal(HttpStatusCode.TooManyRequests, await LoginAsync(client, "198.51.100.7", "203.0.113.22"));
    }

    [Fact]
    public async Task Disabled_ByDefault_IgnoresForwardedFor_EvenFromTheProxyAddress()
    {
        await using var factory = CreateFactory(false);
        using var client = CreateClient(factory);

        Assert.Equal(HttpStatusCode.Unauthorized, await LoginAsync(client, TrustedProxy, "203.0.113.30"));
        Assert.Equal(HttpStatusCode.Unauthorized, await LoginAsync(client, TrustedProxy, "203.0.113.31"));
        Assert.Equal(HttpStatusCode.TooManyRequests, await LoginAsync(client, TrustedProxy, "203.0.113.32"));
    }

    [Fact]
    public async Task Enabled_WithoutTrustedEntries_FailsStartup()
    {
        await using var factory = CreateFactory(true);

        var ex = Assert.ThrowsAny<Exception>(() => factory.CreateClient());
        Assert.Contains("requires at least one entry", ex.ToString());
    }

    /// <summary>Test server has no socket: set the peer address from a header, ahead of the app's own pipeline.</summary>
    private sealed class FakePeerStartupFilter : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                if (context.Request.Headers.TryGetValue(PeerHeader, out var peer))
                {
                    context.Connection.RemoteIpAddress = IPAddress.Parse(peer.ToString());
                }

                return nextMiddleware(context);
            });
            next(app);
        };
    }
}
