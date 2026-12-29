using EnterpriseRag.API.Health;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace EnterpriseRag.API.IntegrationTests;

/// <summary>The probe reaches out to Ollama and Qdrant on every real run, so its short cache is what keeps it from being an amplifier.</summary>
public sealed class DependencyHealthProbeTests
{
    private sealed class CountingHealth : HealthCheckService
    {
        public int Runs { get; private set; }

        public override Task<HealthReport> CheckHealthAsync(Func<HealthCheckRegistration, bool>? predicate, CancellationToken cancellationToken = default)
        {
            Runs++;
            return Task.FromResult(new HealthReport(new Dictionary<string, HealthReportEntry>(), TimeSpan.Zero));
        }
    }

    private sealed class ManualClock(DateTimeOffset start) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = start;

        public override DateTimeOffset GetUtcNow() => Now;
    }

    private static DependencyHealthProbe Create(CountingHealth health, ManualClock clock, string? seconds)
    {
        var settings = new Dictionary<string, string?>();
        if (seconds is not null)
        {
            settings["Health:DependenciesCacheSeconds"] = seconds;
        }

        return new DependencyHealthProbe(health, clock, new ConfigurationBuilder().AddInMemoryCollection(settings).Build());
    }

    [Fact]
    public async Task Calls_WithinTheCacheWindow_ShareOneRun_AndALaterCallRunsAgain()
    {
        var health = new CountingHealth();
        var clock = new ManualClock(DateTimeOffset.Parse("2026-12-20T10:00:00Z"));
        var probe = Create(health, clock, seconds: null); // default: 5 s

        var first = await probe.CheckAsync(CancellationToken.None);
        clock.Now += TimeSpan.FromSeconds(4.9);
        var second = await probe.CheckAsync(CancellationToken.None);
        clock.Now += TimeSpan.FromSeconds(0.2);
        await probe.CheckAsync(CancellationToken.None);

        Assert.Same(first, second);
        Assert.Equal(2, health.Runs);
    }

    [Fact]
    public async Task ZeroSeconds_DisablesTheCache()
    {
        var health = new CountingHealth();
        var probe = Create(health, new ManualClock(DateTimeOffset.UtcNow), seconds: "0");

        await probe.CheckAsync(CancellationToken.None);
        await probe.CheckAsync(CancellationToken.None);

        Assert.Equal(2, health.Runs);
    }

    [Fact]
    public async Task ConcurrentCallers_ShareOneRun()
    {
        var health = new CountingHealth();
        var probe = Create(health, new ManualClock(DateTimeOffset.UtcNow), seconds: null);

        await Task.WhenAll(Enumerable.Range(0, 20).Select(_ => probe.CheckAsync(CancellationToken.None)));

        Assert.Equal(1, health.Runs);
    }
}
