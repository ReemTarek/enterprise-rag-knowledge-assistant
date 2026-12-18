using EnterpriseRag.Application.Abstractions;

namespace EnterpriseRag.Infrastructure.Tests.Storage;

/// <summary>
/// Behaviour every <see cref="IFileStorageService"/> must have. Run against local disk always, against an in-process S3
/// stub, and against a real S3-compatible endpoint when <c>S3_TEST_SERVICE_URL</c> is configured (Category=S3).
/// </summary>
/// <summary>
/// Tests that assert on process-wide allocation (<c>GC.GetTotalAllocatedBytes</c>) must not overlap with any other test:
/// a parallel test that allocates (SQL, S3 stub, 30 MB streams) would be counted and fail the bound at random. xunit
/// runs a collection with <c>DisableParallelization</c> alone, after all parallel collections.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class AllocationSensitiveCollection
{
    public const string Name = "AllocationSensitive";
}

public abstract class StorageContractTests
{
    protected abstract IFileStorageService Storage { get; }

    /// <summary>Allocation ceiling while saving 30 MB. In-process stubs allocate on the server side of the same process.</summary>
    protected virtual long SaveAllocationBound => 12L * 1024 * 1024;

    protected static string NewKey() => $"kb/{Guid.NewGuid():N}/{Guid.NewGuid():N}/{Guid.NewGuid():N}";

    private static byte[] Bytes(int length, int seed = 1)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        return data;
    }

    [Fact]
    public async Task Save_ThenRead_RoundTripsBytes()
    {
        var key = NewKey();
        var data = Bytes(300_000);

        await Storage.SaveAsync(key, new MemoryStream(data), CancellationToken.None);

        await using var read = await Storage.OpenReadAsync(key, CancellationToken.None);
        using var copy = new MemoryStream();
        await read.CopyToAsync(copy);
        Assert.Equal(data, copy.ToArray());
    }

    [Fact]
    public async Task Save_Overwrite_ReplacesContent_AndFailedOverwriteKeepsOldContent()
    {
        var key = NewKey();
        var first = Bytes(1000, 1);
        await Storage.SaveAsync(key, new MemoryStream(first), CancellationToken.None);

        await Assert.ThrowsAnyAsync<Exception>(() =>
            Storage.SaveAsync(key, new FailingStream(failAfter: 500), CancellationToken.None));

        await using (var read = await Storage.OpenReadAsync(key, CancellationToken.None))
        {
            using var copy = new MemoryStream();
            await read.CopyToAsync(copy);
            Assert.Equal(first, copy.ToArray());
        }

        var second = Bytes(2000, 2);
        await Storage.SaveAsync(key, new MemoryStream(second), CancellationToken.None);
        await using var read2 = await Storage.OpenReadAsync(key, CancellationToken.None);
        using var copy2 = new MemoryStream();
        await read2.CopyToAsync(copy2);
        Assert.Equal(second, copy2.ToArray());
    }

    [Fact]
    public async Task Save_FailedFirstWrite_PublishesNothing()
    {
        var key = NewKey();

        await Assert.ThrowsAnyAsync<Exception>(() =>
            Storage.SaveAsync(key, new FailingStream(failAfter: 500), CancellationToken.None));

        Assert.False(await Storage.ExistsAsync(key, CancellationToken.None));
    }

    [Fact]
    public async Task Delete_Missing_IsNoOp()
    {
        await Storage.DeleteAsync(NewKey(), CancellationToken.None);
    }

    [Fact]
    public async Task Delete_Existing_RemovesObject_AndIsIdempotent()
    {
        var key = NewKey();
        await Storage.SaveAsync(key, new MemoryStream(Bytes(10)), CancellationToken.None);

        await Storage.DeleteAsync(key, CancellationToken.None);
        await Storage.DeleteAsync(key, CancellationToken.None);

        Assert.False(await Storage.ExistsAsync(key, CancellationToken.None));
    }

    [Fact]
    public async Task Exists_ReflectsState()
    {
        var key = NewKey();
        Assert.False(await Storage.ExistsAsync(key, CancellationToken.None));

        await Storage.SaveAsync(key, new MemoryStream(Bytes(10)), CancellationToken.None);
        Assert.True(await Storage.ExistsAsync(key, CancellationToken.None));
    }

    [Fact]
    public async Task OpenRead_Missing_ThrowsFileNotFound()
    {
        await Assert.ThrowsAsync<FileNotFoundException>(() => Storage.OpenReadAsync(NewKey(), CancellationToken.None));
    }

    [Theory]
    [InlineData("../escape")]
    [InlineData("kb/../../escape")]
    [InlineData("/absolute/path")]
    [InlineData("C:/windows/x")]
    [InlineData("C:\\windows\\x")]
    [InlineData("kb\\x")]
    [InlineData("kb//x")]
    [InlineData("kb/x/")]
    [InlineData("kb/./x")]
    [InlineData("kb/x.txt")]
    [InlineData("kb/con")]
    [InlineData("kb/x:stream")]
    [InlineData("kb/%2e%2e/x")]
    [InlineData("kb/\u00e9")]
    [InlineData("")]
    [InlineData(" ")]
    public async Task Key_WithTraversalOrUnsafeCharacters_IsRejected_ByEveryOperation(string key)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => Storage.SaveAsync(key, new MemoryStream([1]), CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => Storage.OpenReadAsync(key, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => Storage.DeleteAsync(key, CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(() => Storage.ExistsAsync(key, CancellationToken.None));
    }

    [Fact]
    public async Task Key_TooLong_IsRejected()
    {
        await Assert.ThrowsAsync<ArgumentException>(() =>
            Storage.ExistsAsync("kb/" + new string('a', 600), CancellationToken.None));
    }

    [Fact]
    public async Task Save_LargeStream_DoesNotBufferWholeFile()
    {
        var key = NewKey();
        const long length = 30L * 1024 * 1024;
        var source = new GeneratedStream(length);

        GC.Collect();
        var before = GC.GetTotalAllocatedBytes(precise: true);
        await Storage.SaveAsync(key, source, CancellationToken.None);
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        Assert.Equal(length, source.Produced);
        Assert.True(allocated < SaveAllocationBound, $"allocated {allocated} bytes while saving {length} bytes");

        await using var read = await Storage.OpenReadAsync(key, CancellationToken.None);
        var total = 0L;
        var buffer = new byte[81920];
        int n;
        while ((n = await read.ReadAsync(buffer)) > 0)
        {
            total += n;
        }

        Assert.Equal(length, total);
    }

    [Fact]
    public async Task Save_Cancelled_PublishesNothing()
    {
        var key = NewKey();
        using var cts = new CancellationTokenSource();
        var source = new GeneratedStream(30L * 1024 * 1024, onRead: produced =>
        {
            if (produced > 1_000_000)
            {
                cts.Cancel();
            }
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Storage.SaveAsync(key, source, cts.Token));

        Assert.False(await Storage.ExistsAsync(key, CancellationToken.None));
    }

    /// <summary>Produces zero bytes without allocating the content; counts what was produced.</summary>
    protected sealed class GeneratedStream(long length, Action<long>? onRead = null) : Stream
    {
        public long Produced { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => Produced; set => throw new NotSupportedException(); }
        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            var n = (int)Math.Min(buffer.Length, length - Produced);
            buffer[..n].Clear();
            Produced += n;
            onRead?.Invoke(Produced);
            return n;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    /// <summary>Delivers <paramref name="failAfter"/> bytes and then throws an I/O error.</summary>
    protected sealed class FailingStream(long failAfter) : Stream
    {
        private long _read;

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _read; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_read >= failAfter)
            {
                throw new IOException("injected failure");
            }

            var n = (int)Math.Min(buffer.Length, failAfter - _read);
            buffer[..n].Fill(7);
            _read += n;
            return n;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
