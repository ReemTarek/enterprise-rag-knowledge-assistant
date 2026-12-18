using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Infrastructure.Storage;
using EnterpriseRag.Shared.Options;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace EnterpriseRag.Infrastructure.Tests.Storage;

public sealed class StorageRegistrationTests
{
    private static ServiceProvider Build(Dictionary<string, string?> settings)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(settings).Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddDocumentStorage(configuration);
        return services.BuildServiceProvider(validateScopes: true);
    }

    [Fact]
    public void Local_Provider_RegistersLocalStorage_Inspector_AndNoOpScanner()
    {
        using var sp = Build(new() { ["Storage:Provider"] = "Local", ["Storage:Local:RootPath"] = Path.GetTempPath() });

        Assert.IsType<LocalFileStorageService>(sp.GetRequiredService<IFileStorageService>());
        Assert.IsType<FileInspector>(sp.GetRequiredService<IFileInspector>());
        Assert.IsType<NoOpFileScanner>(sp.GetRequiredService<IFileScanner>());
        Assert.Equal(26_214_400, sp.GetRequiredService<StorageOptions>().MaxFileSizeBytes);
    }

    [Fact]
    public void S3_Provider_RegistersS3Storage_WithoutContactingAnything()
    {
        var previous = Environment.GetEnvironmentVariable("AWS_ACCESS_KEY_ID");
        Environment.SetEnvironmentVariable("AWS_ACCESS_KEY_ID", "test");
        Environment.SetEnvironmentVariable("AWS_SECRET_ACCESS_KEY", "test");
        try
        {
            using var sp = Build(new()
            {
                ["Storage:Provider"] = "s3",
                ["Storage:S3:BucketName"] = "b",
                ["Storage:S3:Region"] = "eu-central-1",
                ["Storage:S3:ServiceUrl"] = "http://127.0.0.1:9",
                ["Storage:S3:ForcePathStyle"] = "true",
            });

            Assert.IsType<S3FileStorageService>(sp.GetRequiredService<IFileStorageService>());
        }
        finally
        {
            Environment.SetEnvironmentVariable("AWS_ACCESS_KEY_ID", previous);
            Environment.SetEnvironmentVariable("AWS_SECRET_ACCESS_KEY", null);
        }
    }

    [Theory]
    [InlineData("Azure", null, null)]
    [InlineData("Local", null, null)]
    [InlineData("S3", null, "eu-central-1")]
    public void InvalidConfiguration_FailsWhenOptionsAreResolved(string provider, string? bucket, string? region)
    {
        using var sp = Build(new()
        {
            ["Storage:Provider"] = provider,
            ["Storage:S3:BucketName"] = bucket,
            ["Storage:S3:Region"] = region,
        });

        Assert.Throws<OptionsValidationException>(() => sp.GetRequiredService<IOptions<StorageOptions>>().Value);
    }
}
