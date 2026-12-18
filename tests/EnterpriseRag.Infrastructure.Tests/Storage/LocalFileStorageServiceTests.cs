using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Infrastructure.Storage;

namespace EnterpriseRag.Infrastructure.Tests.Storage;

[Collection(AllocationSensitiveCollection.Name)]
public sealed class LocalFileStorageServiceTests : StorageContractTests, IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rag-local-" + Guid.NewGuid().ToString("N"));
    private readonly LocalFileStorageService _storage;

    public LocalFileStorageServiceTests()
    {
        _storage = new LocalFileStorageService(_root);
    }

    protected override IFileStorageService Storage => _storage;

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    [Fact]
    public async Task Save_CreatesNestedDirectories_UnderRoot_AndLeavesNoTempFiles()
    {
        var key = NewKey();
        await Storage.SaveAsync(key, new MemoryStream([1, 2, 3]), CancellationToken.None);

        var files = Directory.GetFiles(_root, "*", SearchOption.AllDirectories);
        var file = Assert.Single(files);
        Assert.StartsWith(Path.GetFullPath(_root), Path.GetFullPath(file), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(key.Split('/')[^1], Path.GetFileName(file));
    }

    [Fact]
    public async Task Save_Failure_LeavesNoTempFiles()
    {
        await Assert.ThrowsAnyAsync<Exception>(() =>
            Storage.SaveAsync(NewKey(), new FailingStream(100), CancellationToken.None));

        Assert.Empty(Directory.GetFiles(_root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public void Constructor_RequiresAbsoluteOrResolvableRoot()
    {
        Assert.Throws<ArgumentException>(() => new LocalFileStorageService(" "));
    }
}
