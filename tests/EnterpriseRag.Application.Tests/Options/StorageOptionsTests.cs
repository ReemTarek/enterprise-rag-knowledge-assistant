using EnterpriseRag.Shared.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace EnterpriseRag.Application.Tests.Options;

public class StorageOptionsTests
{
    private static ServiceProvider Build(Dictionary<string, string?> values)
    {
        IConfiguration config = new ConfigurationBuilder().AddInMemoryCollection(values).Build();
        var services = new ServiceCollection();
        services.AddValidatedOptions<StorageOptions>(config, StorageOptions.SectionName);
        return services.BuildServiceProvider();
    }

    private static Dictionary<string, string?> ValidLocal() => new() { ["Storage:Local:RootPath"] = "/data/rag-files" };

    private static Dictionary<string, string?> ValidS3() => new()
    {
        ["Storage:Provider"] = "S3",
        ["Storage:S3:BucketName"] = "rag-documents",
        ["Storage:S3:Region"] = "eu-central-1",
    };

    private static StorageOptions Resolve(Dictionary<string, string?> values)
    {
        using var sp = Build(values);
        return sp.GetRequiredService<IOptions<StorageOptions>>().Value;
    }

    private static void AssertInvalid(Dictionary<string, string?> values)
    {
        using var sp = Build(values);
        Assert.Throws<OptionsValidationException>(() => sp.GetRequiredService<IOptions<StorageOptions>>().Value);
    }

    [Fact]
    public void StorageOptions_Defaults_MatchSpec()
    {
        var o = new StorageOptions();
        Assert.Equal("Storage", StorageOptions.SectionName);
        Assert.Equal("Local", o.Provider);
        Assert.Equal(26_214_400, o.MaxFileSizeBytes);
        Assert.Equal(60, o.PurgeGraceMinutes);
        Assert.Equal(10, o.PurgeIntervalMinutes);
        Assert.Equal(string.Empty, o.Local.RootPath);
        Assert.Equal(string.Empty, o.S3.BucketName);
        Assert.Equal(string.Empty, o.S3.Region);
        Assert.Null(o.S3.ServiceUrl);
        Assert.False(o.S3.ForcePathStyle);
    }

    [Fact]
    public void StorageOptions_Validation_ValidLocal_Binds()
    {
        var o = Resolve(ValidLocal());
        Assert.True(o.IsLocal);
        Assert.False(o.IsS3);
        Assert.Equal("/data/rag-files", o.Local.RootPath);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("4")]
    [InlineData("10081")]
    public void StorageOptions_TempSweepAgeMinutes_RejectsOutOfRange(string value)
    {
        var values = ValidLocal();
        values["Storage:TempSweepAgeMinutes"] = value;
        AssertInvalid(values);
    }

    [Fact]
    public void StorageOptions_TempSweepAgeMinutes_DefaultsToSixty()
    {
        Assert.Equal(60, Resolve(ValidLocal()).TempSweepAgeMinutes);
    }

    [Fact]
    public void StorageOptions_Validation_ValidS3_BindsAllValues()
    {
        var values = ValidS3();
        values["Storage:Provider"] = "s3"; // case-insensitive
        values["Storage:S3:ServiceUrl"] = "http://localhost:4566";
        values["Storage:S3:ForcePathStyle"] = "true";
        values["Storage:MaxFileSizeBytes"] = "1048576";
        values["Storage:PurgeGraceMinutes"] = "120";
        values["Storage:PurgeIntervalMinutes"] = "5";

        var o = Resolve(values);

        Assert.True(o.IsS3);
        Assert.Equal("rag-documents", o.S3.BucketName);
        Assert.Equal("eu-central-1", o.S3.Region);
        Assert.Equal("http://localhost:4566", o.S3.ServiceUrl);
        Assert.True(o.S3.ForcePathStyle);
        Assert.Equal(1_048_576, o.MaxFileSizeBytes);
        Assert.Equal(120, o.PurgeGraceMinutes);
        Assert.Equal(5, o.PurgeIntervalMinutes);
    }

    [Fact]
    public void StorageOptions_Validation_S3DoesNotRequireLocalRootPath() => Assert.True(Resolve(ValidS3()).IsS3);

    [Theory]
    [InlineData("Azure")]
    [InlineData("")]
    [InlineData("Local ")]
    public void StorageOptions_Validation_UnknownProvider_Fails(string provider)
    {
        var values = ValidLocal();
        values["Storage:Provider"] = provider;
        AssertInvalid(values);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void StorageOptions_Validation_LocalWithoutRootPath_Fails(string? rootPath) =>
        AssertInvalid(new() { ["Storage:Provider"] = "local", ["Storage:Local:RootPath"] = rootPath });

    [Theory]
    [InlineData("Storage:S3:BucketName")]
    [InlineData("Storage:S3:Region")]
    public void StorageOptions_Validation_S3WithoutBucketOrRegion_Fails(string key)
    {
        var values = ValidS3();
        values[key] = " ";
        AssertInvalid(values);
    }

    [Theory]
    [InlineData("ftp://localhost:4566")]
    [InlineData("localhost:4566")]
    public void StorageOptions_Validation_S3ServiceUrlMustBeHttp(string url)
    {
        var values = ValidS3();
        values["Storage:S3:ServiceUrl"] = url;
        AssertInvalid(values);
    }

    [Theory]
    [InlineData("Storage:MaxFileSizeBytes", "0")]
    [InlineData("Storage:MaxFileSizeBytes", "1073741825")]
    [InlineData("Storage:PurgeGraceMinutes", "0")]
    [InlineData("Storage:PurgeGraceMinutes", "10081")]
    [InlineData("Storage:PurgeIntervalMinutes", "0")]
    [InlineData("Storage:PurgeIntervalMinutes", "1441")]
    public void StorageOptions_Validation_OutOfRange_Fails(string key, string value)
    {
        var values = ValidLocal();
        values[key] = value;
        AssertInvalid(values);
    }

    [Theory]
    [InlineData("Storage:MaxFileSizeBytes", "1")]
    [InlineData("Storage:MaxFileSizeBytes", "1073741824")]
    [InlineData("Storage:PurgeGraceMinutes", "10080")]
    [InlineData("Storage:PurgeIntervalMinutes", "1440")]
    public void StorageOptions_Validation_Boundaries_AreAccepted(string key, string value)
    {
        var values = ValidLocal();
        values[key] = value;
        Assert.NotNull(Resolve(values));
    }
}
