using System.IO.Compression;
using EnterpriseRag.Infrastructure.Storage;

namespace EnterpriseRag.Infrastructure.Tests.Storage;

public sealed class BoundedReadStreamTests
{
    [Fact]
    public void BoundedReadStream_ReadsExactlyLimit_WithoutThrowing()
    {
        using var stream = new BoundedReadStream(new MemoryStream(new byte[100]), 100);
        var buffer = new byte[256];
        var total = 0;
        int n;
        while ((n = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            total += n;
        }

        Assert.Equal(100, total);
    }

    [Fact]
    public void BoundedReadStream_ThrowsInflatedSizeLimit_OnOneByteOverLimit()
    {
        using var stream = new BoundedReadStream(new MemoryStream(new byte[101]), 100);
        var buffer = new byte[256];
        var ex = Assert.Throws<InflatedSizeLimitException>(() =>
        {
            while (stream.Read(buffer, 0, buffer.Length) > 0)
            {
            }
        });
        Assert.Equal(100, ex.Limit);
    }

    [Fact]
    public async Task BoundedReadStream_ThrowsInflatedSizeLimit_OnAsyncReadOverLimit()
    {
        await using var stream = new BoundedReadStream(new MemoryStream(new byte[101]), 100);
        var buffer = new byte[256];
        await Assert.ThrowsAsync<InflatedSizeLimitException>(async () =>
        {
            while (await stream.ReadAsync(buffer.AsMemory()) > 0)
            {
            }
        });
    }

    [Fact]
    public void ZipEntryReader_ThrowsWhenEntryInflatesBeyondCap_EvenIfHeaderDeclaresTenBytes()
    {
        var zipBytes = BuildZipWithForgedSize("big.bin", new byte[5 * 1024 * 1024], declared: 10);
        using var zip = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read);
        var entry = zip.GetEntry("big.bin")!;
        Assert.Equal(10, entry.Length); // the forged declaration is what ZipArchive reports

        using var bounded = ZipEntryReader.OpenBounded(entry, 1024 * 1024);
        // .NET 11 itself stops an entry at its declared size and fails the CRC check (InvalidDataException).
        var ex = Record.Exception(() => bounded.CopyTo(Stream.Null));
        Assert.True(ex is InvalidDataException or InflatedSizeLimitException, ex?.GetType().Name ?? "no exception");
    }

    [Fact]
    public void ZipEntryReader_ThrowsInflatedSizeLimit_WhenHeaderDeclaresMoreThanCapButContentExceedsToo()
    {
        // Declared 100 MiB (passes any declared-size pre-filter that is lenient), real content 5 MiB, cap 1 MiB.
        var zipBytes = BuildZipWithForgedSize("big.bin", new byte[5 * 1024 * 1024], declared: 100u * 1024 * 1024);
        using var zip = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read);

        using var bounded = ZipEntryReader.OpenBounded(zip.GetEntry("big.bin")!, 1024 * 1024);
        Assert.Throws<InflatedSizeLimitException>(() => bounded.CopyTo(Stream.Null));
    }

    [Fact]
    public void ZipEntryReader_ReadsEntryWithinCap()
    {
        var zipBytes = BuildZipWithForgedSize("ok.bin", new byte[1000], declared: 1000);
        using var zip = new ZipArchive(new MemoryStream(zipBytes), ZipArchiveMode.Read);
        using var bounded = ZipEntryReader.OpenBounded(zip.GetEntry("ok.bin")!, 1024);
        using var sink = new MemoryStream();
        bounded.CopyTo(sink);
        Assert.Equal(1000, sink.Length);
    }

    /// <summary>One stored-by-deflate entry whose local header and central directory claim <paramref name="declared"/> uncompressed bytes.</summary>
    private static byte[] BuildZipWithForgedSize(string name, byte[] content, uint declared)
    {
        var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            var entry = zip.CreateEntry(name, CompressionLevel.SmallestSize);
            using var s = entry.Open();
            s.Write(content);
        }

        var bytes = ms.ToArray();
        // local file header: signature 50 4B 03 04, uncompressed size at offset 22
        // central directory header: signature 50 4B 01 02, uncompressed size at offset 24
        var patched = 0;
        for (var i = 0; i < bytes.Length - 28; i++)
        {
            if (bytes[i] == 0x50 && bytes[i + 1] == 0x4B && bytes[i + 2] == 0x03 && bytes[i + 3] == 0x04)
            {
                BitConverter.TryWriteBytes(bytes.AsSpan(i + 22, 4), declared);
                patched++;
            }
            else if (bytes[i] == 0x50 && bytes[i + 1] == 0x4B && bytes[i + 2] == 0x01 && bytes[i + 3] == 0x02)
            {
                BitConverter.TryWriteBytes(bytes.AsSpan(i + 24, 4), declared);
                patched++;
            }
        }

        Assert.True(patched >= 2, "expected to patch the local header and the central directory");
        return bytes;
    }
}
