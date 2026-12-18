using Amazon.Runtime;
using Amazon.S3;
using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Infrastructure.Storage;

namespace EnterpriseRag.Infrastructure.Tests.Storage;

/// <summary>The S3 adapter's real SDK code path against the in-process stub: no network, no cloud resource, no credentials.</summary>
[Collection(AllocationSensitiveCollection.Name)]
public sealed class S3FileStorageServiceTests : StorageContractTests, IDisposable
{
    private const string Bucket = "test-bucket";
    private readonly FakeS3Server _server = new(Bucket);
    private readonly IAmazonS3 _client;
    private readonly S3FileStorageService _storage;

    public S3FileStorageServiceTests()
    {
        _client = S3ClientFactory.Create(
            new EnterpriseRag.Shared.Options.S3StorageOptions
            {
                BucketName = Bucket,
                Region = "us-east-1",
                ServiceUrl = _server.Url,
                ForcePathStyle = true,
            },
            new BasicAWSCredentials("test-access-key", "test-secret-key"));
        _storage = new S3FileStorageService(_client, Bucket);
    }

    protected override IFileStorageService Storage => _storage;

    // The stub lives in this process and buffers request bodies; the streaming property is asserted via part sizes below.
    protected override long SaveAllocationBound => long.MaxValue;

    public void Dispose()
    {
        _client.Dispose();
        _server.Dispose();
    }

    [Fact]
    public async Task ReadStream_Position_CountsBytesRead_WithoutThrowing()
    {
        var key = NewKey();
        await Storage.SaveAsync(key, new MemoryStream(new byte[5000]), CancellationToken.None);

        await using var read = await Storage.OpenReadAsync(key, CancellationToken.None);
        Assert.Equal(0, read.Position);
        var buffer = new byte[1200];
        var n = await read.ReadAsync(buffer);
        Assert.Equal(n, read.Position);
        n += await read.ReadAsync(buffer);
        Assert.Equal(n, read.Position);
        Assert.Equal(5000, read.Length);
    }

    [Fact]
    public async Task Save_SendsServerSideEncryption_AndNoPublicAcl()
    {
        await Storage.SaveAsync(NewKey(), new MemoryStream([1, 2, 3]), CancellationToken.None);

        var headers = Assert.Single(_server.UploadHeaders);
        Assert.Equal("AES256", headers["x-amz-server-side-encryption"]);
        Assert.False(headers.ContainsKey("x-amz-acl"), "objects stay private via bucket policy; no ACL is sent");
    }

    [Fact]
    public async Task Save_LargeStream_UsesMultipart_AndLeavesNoOpenUploadAfterFailure()
    {
        await Assert.ThrowsAnyAsync<Exception>(() =>
            Storage.SaveAsync(NewKey(), new FailingStream(failAfter: 20L * 1024 * 1024), CancellationToken.None));

        Assert.Equal(0, _server.ObjectCount);
        Assert.Equal(0, _server.OpenMultipartUploads);
    }

    [Fact]
    public async Task Save_30MbUnknownLengthStream_IsSentAsBoundedMultipartParts()
    {
        var key = NewKey();
        await Storage.SaveAsync(key, new GeneratedStream(30L * 1024 * 1024), CancellationToken.None);

        Assert.True(_server.PartCount >= 3, $"parts: {_server.PartCount}");
        Assert.True(_server.MaxPartBytes <= 16 * 1024 * 1024, $"largest part {_server.MaxPartBytes}");
        Assert.True(await Storage.ExistsAsync(key, CancellationToken.None));
    }
}

public sealed class RealS3EndpointFactAttribute : FactAttribute
{
    public const string EnvVariable = "S3_TEST_SERVICE_URL";

    public RealS3EndpointFactAttribute()
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(EnvVariable)))
        {
            Skip = $"Category=S3: set {EnvVariable} (plus S3_TEST_BUCKET and AWS credentials) to run against a real S3-compatible endpoint. "
                + "Never point this at a production bucket; nothing in CI creates cloud resources.";
        }
    }
}

[Trait("Category", "S3")]
public sealed class RealS3EndpointSmokeTests
{
    [RealS3EndpointFact]
    public async Task RoundTrip_DeleteAndMissingObject_AgainstConfiguredEndpoint()
    {
        using var client = S3ClientFactory.Create(new EnterpriseRag.Shared.Options.S3StorageOptions
        {
            BucketName = Environment.GetEnvironmentVariable("S3_TEST_BUCKET") ?? "rag-test",
            Region = Environment.GetEnvironmentVariable("AWS_REGION") ?? "us-east-1",
            ServiceUrl = Environment.GetEnvironmentVariable(RealS3EndpointFactAttribute.EnvVariable),
            ForcePathStyle = true,
        });
        var storage = new S3FileStorageService(client, Environment.GetEnvironmentVariable("S3_TEST_BUCKET") ?? "rag-test");
        var key = $"kb/{Guid.NewGuid():N}/{Guid.NewGuid():N}/{Guid.NewGuid():N}";

        await storage.SaveAsync(key, new MemoryStream([1, 2, 3]), CancellationToken.None);
        await using (var read = await storage.OpenReadAsync(key, CancellationToken.None))
        {
            using var copy = new MemoryStream();
            await read.CopyToAsync(copy);
            Assert.Equal([1, 2, 3], copy.ToArray());
        }

        await storage.DeleteAsync(key, CancellationToken.None);
        await Assert.ThrowsAsync<FileNotFoundException>(() => storage.OpenReadAsync(key, CancellationToken.None));
    }
}
