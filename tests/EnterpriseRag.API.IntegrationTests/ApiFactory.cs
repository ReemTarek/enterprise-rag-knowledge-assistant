using EnterpriseRag.API.IntegrationTests.Support;
using EnterpriseRag.Domain.Common;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseRag.API.IntegrationTests;

/// <param name="settings">Extra configuration values (added after the defaults below, so they win).</param>
public sealed class ApiFactory(
    string environment = "Production",
    string? connectionString = null,
    IReadOnlyDictionary<string, string?>? settings = null,
    Action<IServiceCollection>? configureServices = null) : WebApplicationFactory<Program>
{
    // Short connect timeout: the startup admin seed probes the database and must give up quickly when it is down.
    public const string FakeConnectionString =
        "Server=localhost,1;Database=Fake;User Id=x;Password=x;Connect Timeout=2;TrustServerCertificate=True";

    public const string SecretMessage = "super-secret-internal-detail";

    public const string TestSigningKey = "api-test-signing-key-at-least-32-bytes-long";

    /// <summary>Used as both issuer and audience.</summary>
    public const string TestIssuer = "EnterpriseRag.Tests";

    /// <summary>Private object-storage root of this host (a fresh temp directory, deleted on dispose).</summary>
    public string StorageRoot { get; } = Path.Combine(Path.GetTempPath(), "rag-api-tests", Guid.NewGuid().ToString("N"));

    public override async ValueTask DisposeAsync()
    {
        await base.DisposeAsync();
        try
        {
            if (Directory.Exists(StorageRoot))
            {
                Directory.Delete(StorageRoot, recursive: true);
            }
        }
        catch (IOException)
        {
            // Temp data only; a locked file must not fail a test.
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment(environment);
        builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Database:ConnectionString"] = connectionString ?? FakeConnectionString,
                ["Jwt:Issuer"] = TestIssuer,
                ["Jwt:Audience"] = TestIssuer,
                ["Jwt:SigningKey"] = TestSigningKey,
                ["Seed:AdminEmail"] = ApiDatabaseFixture.AdminEmail,
                ["Seed:AdminPassword"] = ApiDatabaseFixture.AdminPassword,
                ["Storage:Provider"] = "Local",
                ["Storage:Local:RootPath"] = StorageRoot,
                // Uploads are rate limited per user (20/min in production); the suites upload far more than that.
                ["RateLimit:UploadPermitsPerMinute"] = "10000",
                // Questions are rate limited per user (10/min in production); suites that ask many lower or raise it explicitly.
                ["RateLimit:AnswerPermitsPerMinute"] = "10000",
                // The dependency probe caches for a few seconds in production; tests flip dependencies and expect the next call to see it.
                ["Health:DependenciesCacheSeconds"] = "0",
            }));
        if (settings is not null)
        {
            builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(settings));
        }
        // Test-only endpoints live in TestEndpointsController (this assembly) so they run through the real routing,
        // authorization and exception pipeline.
        builder.ConfigureServices(services =>
        {
            services.AddControllers().AddApplicationPart(typeof(ApiFactory).Assembly);
        });
        // Replacements (fakes) must win over the host registrations, which run after ConfigureServices.
        if (configureServices is not null)
        {
            builder.ConfigureTestServices(configureServices);
        }
    }
}

[AllowAnonymous]
[Route("test")]
public sealed class TestEndpointsController : ControllerBase
{
    [HttpGet("throw")]
    public IActionResult Throw() => throw new InvalidOperationException(ApiFactory.SecretMessage);

    /// <summary>Reads and discards the request body: the baseline for allocation measurements of the test transport.</summary>
    [HttpPost("sink")]
    public async Task<IActionResult> Sink()
    {
        await Request.Body.CopyToAsync(Stream.Null);
        return Ok();
    }

    [HttpGet("domain")]
    public IActionResult Domain() => throw new DomainException("Name is required");

    /// <summary>A dependency failure whose inner exception carries internals that must never reach the client.</summary>
    [HttpGet("unavailable/{code}")]
    public IActionResult Unavailable(string code) =>
        throw new EnterpriseRag.Application.Common.DependencyUnavailableException(code, new InvalidOperationException(ApiFactory.SecretMessage));

    /// <summary>What the Ollama adapter throws for a 4xx or an unreadable body (an InvalidOperationException whose message is a stable code).</summary>
    [HttpGet("ai-fault/{message}")]
    public IActionResult AiFault(string message) => throw new InvalidOperationException(message);

    [HttpGet("busy")]
    public IActionResult Busy() => throw new EnterpriseRag.Application.Common.ServiceBusyException();

    [HttpGet("index-mismatch")]
    public IActionResult Mismatch() => throw new EnterpriseRag.Application.Indexing.IndexMismatchException(ApiFactory.SecretMessage);
}

/// <summary>Stand-in for Task 5's admin endpoints: guarded by the real <c>AdminOnly</c> policy.</summary>
/// <remarks>[ApiController] like every real controller: MVC writes ProblemDetails bodies only for API controllers.</remarks>
[ApiController]
[Route("test")]
public sealed class TestAdminEndpointsController : ControllerBase
{
    [Authorize(Policy = EnterpriseRag.API.Auth.AuthenticationSetup.AdminOnlyPolicy)]
    [HttpGet("admin-only")]
    public IActionResult AdminOnly() => Ok();
}
