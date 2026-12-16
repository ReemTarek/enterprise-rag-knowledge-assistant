using EnterpriseRag.Shared.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace EnterpriseRag.Application.Tests.Options;

public class ForwardedHeadersSettingsTests
{
    private static ForwardedHeadersSettings Resolve(Dictionary<string, string?> values)
    {
        IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddValidatedOptions<ForwardedHeadersSettings>(config, ForwardedHeadersSettings.SectionName);
        using var sp = services.BuildServiceProvider();
        return sp.GetRequiredService<IOptions<ForwardedHeadersSettings>>().Value;
    }

    [Fact]
    public void Defaults_AreDisabledWithNoTrustedProxies()
    {
        var settings = Resolve([]);

        Assert.False(settings.Enabled);
        Assert.Empty(settings.KnownNetworks);
        Assert.Empty(settings.KnownProxies);
        Assert.Equal(1, settings.ForwardLimit);
    }

    [Fact]
    public void Enabled_WithValidEntries_Binds()
    {
        var settings = Resolve(new()
        {
            ["ForwardedHeaders:Enabled"] = "true",
            ["ForwardedHeaders:KnownNetworks:0"] = "172.16.0.0/12",
            ["ForwardedHeaders:KnownNetworks:1"] = "fd00::/8",
            ["ForwardedHeaders:KnownProxies:0"] = "10.1.2.3",
            ["ForwardedHeaders:ForwardLimit"] = "2",
        });

        Assert.True(settings.Enabled);
        Assert.Equal(["172.16.0.0/12", "fd00::/8"], settings.KnownNetworks);
        Assert.Equal(["10.1.2.3"], settings.KnownProxies);
        Assert.Equal(2, settings.ForwardLimit);
    }

    [Fact]
    public void Enabled_WithoutTrustedEntries_Fails()
    {
        var ex = Assert.Throws<OptionsValidationException>(() => Resolve(new() { ["ForwardedHeaders:Enabled"] = "true" }));
        Assert.Contains("requires at least one entry", ex.Message);
    }

    [Theory]
    [InlineData("KnownNetworks", "172.16.0.0")]
    [InlineData("KnownNetworks", "not-a-cidr/8")]
    [InlineData("KnownProxies", "999.1.1.1")]
    [InlineData("KnownProxies", "10.0.0.0/8")]
    public void Enabled_WithMalformedEntry_Fails(string key, string value)
    {
        var values = new Dictionary<string, string?>
        {
            ["ForwardedHeaders:Enabled"] = "true",
            ["ForwardedHeaders:KnownProxies:0"] = "10.0.0.1",
            [$"ForwardedHeaders:{key}:1"] = value,
        };

        var ex = Assert.Throws<OptionsValidationException>(() => Resolve(values));
        Assert.Contains(value, ex.Message);
    }

    [Fact]
    public void Disabled_IgnoresMalformedEntries()
    {
        var settings = Resolve(new() { ["ForwardedHeaders:KnownProxies:0"] = "garbage" });
        Assert.False(settings.Enabled);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("11")]
    public void ForwardLimit_OutOfRange_Fails(string limit) =>
        Assert.Throws<OptionsValidationException>(() => Resolve(new() { ["ForwardedHeaders:ForwardLimit"] = limit }));
}
