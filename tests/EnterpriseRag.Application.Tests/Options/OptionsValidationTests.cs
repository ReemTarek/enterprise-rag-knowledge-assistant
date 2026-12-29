using EnterpriseRag.Shared.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace EnterpriseRag.Application.Tests.Options;

public class OptionsValidationTests
{
    private static ServiceProvider Build(Dictionary<string, string?> values, Action<IServiceCollection, IConfiguration>? register = null)
    {
        IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        if (register is null)
        {
            services.AddValidatedOptions<DatabaseOptions>(config, "Database");
            services.AddValidatedOptions<OllamaOptions>(config, "Ai:Ollama");
            services.AddValidatedOptions<RagOptions>(config, "Rag");
        }
        else
        {
            register(services, config);
        }
        return services.BuildServiceProvider();
    }

    private static Dictionary<string, string?> Valid() => new()
    {
        ["Database:ConnectionString"] = "Host=localhost;Database=rag",
        ["Ai:Ollama:EmbeddingDimensions"] = "1024",
        ["Rag:ChunkSize"] = "700",
        ["Rag:ChunkOverlap"] = "100",
        ["Rag:TopK"] = "5",
    };

    [Fact]
    public void ValidConfiguration_Resolves()
    {
        using var sp = Build(Valid());
        Assert.Equal(1024, sp.GetRequiredService<IOptions<OllamaOptions>>().Value.EmbeddingDimensions);
        Assert.NotNull(sp.GetRequiredService<IOptions<DatabaseOptions>>().Value.ConnectionString);
        Assert.Equal(5, sp.GetRequiredService<IOptions<RagOptions>>().Value.TopK);
    }

    [Fact]
    public void EmptyConnectionString_FailsValidation()
    {
        var v = Valid();
        v["Database:ConnectionString"] = "";
        using var sp = Build(v);
        Assert.Throws<OptionsValidationException>(() => sp.GetRequiredService<IOptions<DatabaseOptions>>().Value);
    }

    [Fact]
    public void NonHttpOllamaBaseUrl_FailsValidation()
    {
        var v = Valid();
        v["Ai:Ollama:BaseUrl"] = "ftp://localhost:11434";
        using var sp = Build(v);
        Assert.Throws<OptionsValidationException>(() => sp.GetRequiredService<IOptions<OllamaOptions>>().Value);
    }

    [Fact]
    public void RelativeOllamaBaseUrl_FailsValidation()
    {
        var v = Valid();
        v["Ai:Ollama:BaseUrl"] = "localhost:11434/foo";
        using var sp = Build(v);
        Assert.Throws<OptionsValidationException>(() => sp.GetRequiredService<IOptions<OllamaOptions>>().Value);
    }

    [Fact]
    public void MissingEmbeddingDimensions_FailsValidation()
    {
        var v = Valid();
        v.Remove("Ai:Ollama:EmbeddingDimensions");
        using var sp = Build(v);
        Assert.Throws<OptionsValidationException>(() => sp.GetRequiredService<IOptions<OllamaOptions>>().Value);
    }

    [Theory]
    [InlineData(100, 100)]
    [InlineData(700, 800)]
    public void ChunkOverlap_GreaterOrEqualChunkSize_FailsValidation(int size, int overlap)
    {
        var v = Valid();
        v["Rag:ChunkSize"] = size.ToString();
        v["Rag:ChunkOverlap"] = overlap.ToString();
        using var sp = Build(v);
        Assert.Throws<OptionsValidationException>(() => sp.GetRequiredService<IOptions<RagOptions>>().Value);
    }

    [Fact]
    public void TopK_Zero_FailsValidation()
    {
        var v = Valid();
        v["Rag:TopK"] = "0";
        using var sp = Build(v);
        Assert.Throws<OptionsValidationException>(() => sp.GetRequiredService<IOptions<RagOptions>>().Value);
    }

    [Theory]
    [InlineData("Rag:ScoreThreshold", "-0.1")]
    [InlineData("Rag:ScoreThreshold", "1.5")]
    [InlineData("Rag:MaxQuestionChars", "0")]
    [InlineData("Rag:MaxContextTokens", "0")]
    [InlineData("Rag:OverfetchMultiplier", "0")]
    [InlineData("Rag:MaxCandidates", "0")]
    public void RetrievalOptions_OutOfRange_FailValidation(string key, string value)
    {
        var v = Valid();
        v[key] = value;
        using var sp = Build(v);
        Assert.Throws<OptionsValidationException>(() => sp.GetRequiredService<IOptions<RagOptions>>().Value);
    }

    [Fact]
    public void RetrievalOptions_Defaults_AreTheDocumentedOnes()
    {
        using var sp = Build(Valid());
        var rag = sp.GetRequiredService<IOptions<RagOptions>>().Value;
        Assert.Equal((0.45f, 2000, 3000, 4, 50), (rag.ScoreThreshold, rag.MaxQuestionChars, rag.MaxContextTokens, rag.OverfetchMultiplier, rag.MaxCandidates));
    }

    [Theory]
    [InlineData("")]
    [InlineData("soon")]
    [InlineData("30 minutes")]
    [InlineData("-")]
    [InlineData("1.5")]
    [InlineData("m")]
    public void InvalidKeepAlive_FailsValidation(string keepAlive)
    {
        var v = Valid();
        v["Ai:Ollama:KeepAlive"] = keepAlive;
        using var sp = Build(v);
        Assert.Throws<OptionsValidationException>(() => sp.GetRequiredService<IOptions<OllamaOptions>>().Value);
    }

    [Theory]
    [InlineData("30m")]
    [InlineData("1h30m")]
    [InlineData("300s")]
    [InlineData("-1")]
    [InlineData("-1m")]
    [InlineData("3600")]
    [InlineData("0")]
    public void ValidKeepAlive_Resolves(string keepAlive)
    {
        var v = Valid();
        v["Ai:Ollama:KeepAlive"] = keepAlive;
        using var sp = Build(v);
        Assert.Equal(keepAlive, sp.GetRequiredService<IOptions<OllamaOptions>>().Value.KeepAlive);
    }

    [Fact]
    public void NumCtxAboveEvictionThreshold_IsAllowed_ButFlagged()
    {
        var v = Valid();
        v["Ai:Ollama:NumCtx"] = "8192";
        using var sp = Build(v);
        var o = sp.GetRequiredService<IOptions<OllamaOptions>>().Value;
        Assert.Equal(8192, o.NumCtx);
        Assert.True(o.NumCtxMayEvictModelsOnSmallGpu);
        Assert.False(new OllamaOptions().NumCtxMayEvictModelsOnSmallGpu);
    }

    [Fact]
    public async Task InvalidOptions_FailHostStartup_BecauseOfValidateOnStart()
    {
        var values = Valid();
        values["Rag:TopK"] = "0";
        using var host = new HostBuilder()
            .ConfigureAppConfiguration(c => c.AddInMemoryCollection(values))
            .ConfigureServices((ctx, services) => services.AddValidatedOptions<RagOptions>(ctx.Configuration, "Rag"))
            .Build();

        // Nothing resolves RagOptions here: only ValidateOnStart can make StartAsync fail.
        await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());
    }

    [Fact]
    public async Task ValidOptions_HostStarts()
    {
        using var host = new HostBuilder()
            .ConfigureAppConfiguration(c => c.AddInMemoryCollection(Valid()))
            .ConfigureServices((ctx, services) => services.AddValidatedOptions<RagOptions>(ctx.Configuration, "Rag"))
            .Build();

        await host.StartAsync();
        await host.StopAsync();
    }

    [Fact]
    public void Defaults_MatchSpec()
    {
        var ai = new AiOptions();
        Assert.Equal("Ollama", ai.Provider);
        Assert.NotNull(ai.Ollama);
        var o = new OllamaOptions();
        Assert.Equal("http://localhost:11434", o.BaseUrl);
        Assert.Equal("qwen3:8b", o.ChatModel);
        Assert.Equal("bge-m3", o.EmbeddingModel);
        Assert.Equal(2, o.MaxConcurrentChats);
        Assert.Equal(60, o.QueueWaitSeconds);
        Assert.Equal(6144, o.NumCtx);
        Assert.Equal("30m", o.KeepAlive);
        Assert.Equal(30, o.QueryTimeoutSeconds);
        Assert.Equal(1, o.QueryMaxRetries);
        Assert.Equal(16, o.EmbeddingBatchSize);
        Assert.Equal(string.Empty, o.QueryPrefix);
        Assert.Equal(string.Empty, o.DocumentPrefix);
        Assert.Equal(180, o.TimeoutSeconds);
        Assert.Equal(0, o.EmbeddingDimensions);
        var r = new RagOptions();
        Assert.Equal(700, r.ChunkSize);
        Assert.Equal(100, r.ChunkOverlap);
        Assert.Equal(5, r.TopK);
    }

    [Fact]
    public async Task ValidateOnStart_FailsHostStartup_WithoutAccessingOptions()
    {
        var builder = Host.CreateApplicationBuilder();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?> { ["Rag:TopK"] = "0" });
        builder.Services.AddValidatedOptions<RagOptions>(builder.Configuration, "Rag");
        using var host = builder.Build();
        await Assert.ThrowsAsync<OptionsValidationException>(() => host.StartAsync());
    }

    [Fact]
    public void Rag_AnswerAndContextBudgets_HaveDefaultsThatFitTheModelContext()
    {
        using var sp = Build(Valid());
        var rag = sp.GetRequiredService<IOptions<RagOptions>>().Value;
        Assert.Equal(700, rag.MaxAnswerTokens);
        Assert.Equal(3000, rag.MaxContextTokens);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("15")]
    [InlineData("100000")]
    public void Rag_MaxAnswerTokens_OutOfRange_FailsValidation(string value)
    {
        var v = Valid();
        v["Rag:MaxAnswerTokens"] = value;
        using var sp = Build(v);
        Assert.Throws<OptionsValidationException>(() => sp.GetRequiredService<IOptions<RagOptions>>().Value);
    }
}

public class JwtOptionsValidationTests
{
    private static JwtOptions Resolve(string signingKey)
    {
        IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Jwt:Issuer"] = "EnterpriseRag",
            ["Jwt:Audience"] = "EnterpriseRag",
            ["Jwt:SigningKey"] = signingKey,
        }).Build();
        var services = new ServiceCollection();
        services.AddValidatedOptions<JwtOptions>(config, JwtOptions.SectionName);
        using var sp = services.BuildServiceProvider();
        return sp.GetRequiredService<IOptions<JwtOptions>>().Value;
    }

    [Fact]
    public void RandomKey_Resolves()
    {
        const string key = "q3Zk9v2Xb7Lm4Np8Rt1Wy6Hc0Df5Gj3Ks9Ae2Bu7Ci4Ev1Fo8Gx5Hz0Iw6Jy3Kt";
        Assert.Equal(key, Resolve(key).SigningKey);
    }

    [Theory]
    [InlineData("CHANGE_ME_at_least_32_bytes_of_random_data_base64url")] // the .env.example value
    [InlineData("prefix-change_me-and-more-than-32-bytes-of-text")]
    public void PlaceholderKey_FailsValidation_EvenWhenLongEnough(string key)
    {
        var ex = Assert.Throws<OptionsValidationException>(() => Resolve(key));
        Assert.Contains("placeholder", ex.Message);
    }

    [Fact]
    public void ShortKey_StillFailsWithLengthMessage()
    {
        var ex = Assert.Throws<OptionsValidationException>(() => Resolve("short"));
        Assert.Contains("at least 32 bytes", ex.Message);
    }
}

public class SecurityOptionsTests
{
    [Fact]
    public void SecurityOptions_Defaults_MatchSpec()
    {
        var s = new SecurityOptions();
        Assert.Equal(5, s.MaxFailedLogins);
        Assert.Equal(15, s.LockoutMinutes);
        Assert.Equal(12, s.MinPasswordLength);
    }

    [Theory]
    [InlineData("Security:MaxFailedLogins", "0")]
    [InlineData("Security:LockoutMinutes", "0")]
    [InlineData("Security:MinPasswordLength", "4")]
    public void SecurityOptions_OutOfRange_FailsValidation(string key, string value)
    {
        IConfiguration config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [key] = value }).Build();
        var services = new ServiceCollection();
        services.AddValidatedOptions<SecurityOptions>(config, SecurityOptions.SectionName);
        using var sp = services.BuildServiceProvider();
        Assert.Throws<OptionsValidationException>(() => sp.GetRequiredService<IOptions<SecurityOptions>>().Value);
    }
}

public class AiOptionsNestedValidationTests
{
    private static ServiceProvider Build(string? baseUrl, string? dims)
    {
        var values = new Dictionary<string, string?>();
        if (baseUrl is not null) values["AI:Ollama:BaseUrl"] = baseUrl;
        if (dims is not null) values["AI:Ollama:EmbeddingDimensions"] = dims;
        IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddValidatedOptions<AiOptions>(config, "AI");
        return services.BuildServiceProvider();
    }

    [Fact]
    public void AiOptions_UnsetEmbeddingDimensions_FailsValidation()
    {
        using var sp = Build(null, null);
        Assert.Throws<OptionsValidationException>(() => sp.GetRequiredService<IOptions<AiOptions>>().Value);
    }

    [Fact]
    public void AiOptions_FtpOllamaBaseUrl_FailsValidation()
    {
        using var sp = Build("ftp://x", "1024");
        Assert.Throws<OptionsValidationException>(() => sp.GetRequiredService<IOptions<AiOptions>>().Value);
    }

    [Fact]
    public void AiOptions_ValidNested_Resolves()
    {
        using var sp = Build(null, "1024");
        Assert.Equal(1024, sp.GetRequiredService<IOptions<AiOptions>>().Value.Ollama.EmbeddingDimensions);
    }
}

public class RateLimitOptionsTests
{
    private static ServiceProvider Build(Dictionary<string, string?> values)
    {
        IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddValidatedOptions<RateLimitOptions>(config, RateLimitOptions.SectionName);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void RateLimitOptions_Defaults_AreTheProductionLimits()
    {
        using var sp = Build([]);
        var o = sp.GetRequiredService<IOptions<RateLimitOptions>>().Value;
        Assert.Equal(10, o.LoginPermitsPerMinute);
        Assert.Equal(30, o.RefreshPermitsPerMinute);
        Assert.Equal(20, o.UploadPermitsPerMinute);
    }

    [Fact]
    public void RateLimitOptions_BindsConfiguredValues()
    {
        using var sp = Build(new()
        {
            ["RateLimit:LoginPermitsPerMinute"] = "1000",
            ["RateLimit:RefreshPermitsPerMinute"] = "3000",
        });
        var o = sp.GetRequiredService<IOptions<RateLimitOptions>>().Value;
        Assert.Equal(1000, o.LoginPermitsPerMinute);
        Assert.Equal(3000, o.RefreshPermitsPerMinute);
    }

    [Theory]
    [InlineData("RateLimit:LoginPermitsPerMinute", "0")]
    [InlineData("RateLimit:LoginPermitsPerMinute", "100001")]
    [InlineData("RateLimit:RefreshPermitsPerMinute", "0")]
    [InlineData("RateLimit:RefreshPermitsPerMinute", "-5")]
    [InlineData("RateLimit:UploadPermitsPerMinute", "0")]
    [InlineData("RateLimit:UploadPermitsPerMinute", "100001")]
    [InlineData("RateLimit:AnswerPermitsPerMinute", "0")]
    [InlineData("RateLimit:WindowSeconds", "0")]
    [InlineData("RateLimit:WindowSeconds", "-1")]
    [InlineData("RateLimit:WindowSeconds", "3601")]
    public void RateLimitOptions_OutOfRange_FailsValidation(string key, string value)
    {
        using var sp = Build(new() { [key] = value });
        Assert.Throws<OptionsValidationException>(() => sp.GetRequiredService<IOptions<RateLimitOptions>>().Value);
    }
}

public class QdrantOptionsTests
{
    private static ServiceProvider Build(Dictionary<string, string?> values)
    {
        IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddValidatedOptions<QdrantOptions>(config, QdrantOptions.SectionName);
        return services.BuildServiceProvider();
    }

    [Fact]
    public void Defaults_AreLocalhostNoKeyThirtySeconds()
    {
        using var sp = Build([]);
        var o = sp.GetRequiredService<IOptions<QdrantOptions>>().Value;
        Assert.Equal("http://localhost:6333", o.BaseUrl);
        Assert.Null(o.ApiKey);
        Assert.Equal(30, o.TimeoutSeconds);
    }

    [Theory]
    [InlineData("ftp://qdrant:6333")]
    [InlineData("qdrant:6333")]
    [InlineData("")]
    public void InvalidBaseUrl_FailsValidation(string url)
    {
        using var sp = Build(new() { ["Qdrant:BaseUrl"] = url });
        Assert.Throws<OptionsValidationException>(() => sp.GetRequiredService<IOptions<QdrantOptions>>().Value);
    }

    [Fact]
    public void ZeroTimeout_FailsValidation()
    {
        using var sp = Build(new() { ["Qdrant:TimeoutSeconds"] = "0" });
        Assert.Throws<OptionsValidationException>(() => sp.GetRequiredService<IOptions<QdrantOptions>>().Value);
    }
}
