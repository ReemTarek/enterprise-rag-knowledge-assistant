using System.IO.Compression;
using System.Text;
using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Infrastructure.Storage;

namespace EnterpriseRag.Infrastructure.Tests.Storage;

[Collection(AllocationSensitiveCollection.Name)]
public sealed class FileInspectorTests : IDisposable
{
    private const long Cap = 25L * 1024 * 1024;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "rag-insp-" + Guid.NewGuid().ToString("N"));
    private readonly LocalFileStorageService _storage;
    private readonly FileInspector _inspector;

    public FileInspectorTests()
    {
        _storage = new LocalFileStorageService(_root);
        _inspector = new FileInspector(_storage);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static string Key() => $"kb/{Guid.NewGuid():N}/{Guid.NewGuid():N}/{Guid.NewGuid():N}";

    private static byte[] Pdf(int extra = 100) =>
        [.. "%PDF-1.7\n"u8, .. new byte[extra].Select(_ => (byte)'a'), .. "\n%%EOF"u8];

    private static byte[] DocxBytes(Action<ZipArchive>? customize = null, bool includeWordEntries = true)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            if (includeWordEntries)
            {
                Write(zip, "[Content_Types].xml", "<?xml version=\"1.0\"?><Types/>");
                Write(zip, "word/document.xml", "<?xml version=\"1.0\"?><w:document/>");
            }
            else
            {
                Write(zip, "readme.txt", "hello");
            }

            customize?.Invoke(zip);
        }

        return ms.ToArray();
    }

    private static void Write(ZipArchive zip, string name, string content)
    {
        using var writer = new StreamWriter(zip.CreateEntry(name, CompressionLevel.Optimal).Open(), new UTF8Encoding(false));
        writer.Write(content);
    }

    private async Task<FileInspectionResult> Inspect(byte[] data, string name, long cap = Cap, string? key = null) =>
        await _inspector.InspectAndStoreAsync(new MemoryStream(data), name, cap, key ?? Key(), CancellationToken.None);

    private async Task AssertRejected(byte[] data, string name, string code, long cap = Cap)
    {
        var key = Key();
        var ex = await Assert.ThrowsAsync<FileRejectedException>(() => Inspect(data, name, cap, key));
        Assert.Equal(code, ex.Code);
        Assert.False(await _storage.ExistsAsync(key, CancellationToken.None), "partial object must be deleted");
        Assert.Empty(Directory.Exists(_root) ? Directory.GetFiles(_root, "*", SearchOption.AllDirectories) : []);
    }

    [Fact]
    public async Task Pdf_WithMagicBytes_Accepted_StoresBytes_AndHashes()
    {
        var data = Pdf();
        var key = Key();

        var result = await Inspect(data, "report.PDF", key: key);

        Assert.Equal(DetectedFileType.Pdf, result.Type);
        Assert.Equal(data.Length, result.SizeBytes);
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(data)), result.Sha256Hex);
        await using var read = await _storage.OpenReadAsync(key, CancellationToken.None);
        using var copy = new MemoryStream();
        await read.CopyToAsync(copy);
        Assert.Equal(data, copy.ToArray());
    }

    [Fact]
    public async Task Exe_RenamedToPdf_Rejected() =>
        await AssertRejected([.. "MZ"u8, .. new byte[500]], "invoice.pdf", FileRejectionCodes.ContentMismatch);

    [Fact]
    public async Task Pdf_RenamedToDocx_Rejected() =>
        await AssertRejected(Pdf(), "x.docx", FileRejectionCodes.ContentMismatch);

    [Fact]
    public async Task Html_RenamedToTxt_WithNul_Rejected() =>
        await AssertRejected([.. "<html>"u8, 0, .. "</html>"u8], "notes.txt", FileRejectionCodes.ContentMismatch);

    [Fact]
    public async Task Nul_LateInTxt_Rejected()
    {
        var data = new byte[200_000];
        Array.Fill(data, (byte)'a');
        data[150_000] = 0;
        await AssertRejected(data, "big.txt", FileRejectionCodes.ContentMismatch);
    }

    [Theory]
    [InlineData("x.exe")]
    [InlineData("x")]
    [InlineData("x.pdf.exe")]
    [InlineData("x.html")]
    [InlineData("")]
    public async Task UnsupportedExtension_Rejected(string name) =>
        await AssertRejected(Pdf(), name, FileRejectionCodes.UnsupportedType);

    [Fact]
    public async Task Docx_Valid_Accepted()
    {
        var data = DocxBytes();
        var result = await Inspect(data, "doc.docx");
        Assert.Equal(DetectedFileType.Docx, result.Type);
        Assert.Equal(data.Length, result.SizeBytes);
    }

    [Fact]
    public async Task Docx_ZipBomb_HighRatio_Rejected()
    {
        // ~50 MB of zeros compresses to ~50 KB (ratio ~1000) while the whole file stays tiny.
        var data = DocxBytes(zip =>
        {
            using var s = zip.CreateEntry("word/media/bomb.bin", CompressionLevel.SmallestSize).Open();
            var chunk = new byte[1024 * 1024];
            for (var i = 0; i < 50; i++)
            {
                s.Write(chunk);
            }
        });
        Assert.True(data.Length < 1024 * 1024);

        await AssertRejected(data, "bomb.docx", FileRejectionCodes.Corrupt);
    }

    [Fact]
    public async Task Docx_TooManyEntries_Rejected()
    {
        var data = DocxBytes(zip =>
        {
            for (var i = 0; i < 1001; i++)
            {
                zip.CreateEntry($"word/parts/p{i}.xml").Open().Dispose();
            }
        });

        await AssertRejected(data, "many.docx", FileRejectionCodes.Corrupt);
    }

    [Fact]
    public async Task Docx_DeclaredUncompressedSizeOverLimit_Rejected()
    {
        // Low ratio but large declared total: 3 x 80 MB of random-ish data would be too big to build, so build entries whose
        // declared size is patched in the central directory instead.
        var data = DocxBytes(zip =>
        {
            using var s = zip.CreateEntry("word/media/a.bin", CompressionLevel.NoCompression).Open();
            s.Write(new byte[1000]);
        });
        PatchDeclaredUncompressedSize(data, "word/media/a.bin", 250L * 1024 * 1024, alsoCompressed: 250L * 1024 * 1024);

        await AssertRejected(data, "huge.docx", FileRejectionCodes.TooLarge);
    }

    [Fact]
    public async Task Zip_WithoutWordEntries_Rejected() =>
        await AssertRejected(DocxBytes(includeWordEntries: false), "plain.docx", FileRejectionCodes.ContentMismatch);

    [Fact]
    public async Task Docx_Truncated_Rejected()
    {
        var data = DocxBytes();
        await AssertRejected(data[..(data.Length / 2)], "cut.docx", FileRejectionCodes.Corrupt);
    }

    [Fact]
    public async Task Txt_Valid_AcceptedIncludingMultiByteAndBom()
    {
        var text = "\uFEFFHello \u00e9\u4e2d\u6587 \U0001F600 \u0645\u0631\u062d\u0628\u0627\n";
        var data = Encoding.UTF8.GetBytes(text);
        var result = await Inspect(data, "a.txt");
        Assert.Equal(DetectedFileType.Txt, result.Type);
        Assert.Equal(data.Length, result.SizeBytes);
    }

    [Fact]
    public async Task Txt_MultiByteSequenceSplitAcrossReads_Accepted()
    {
        var data = Encoding.UTF8.GetBytes(string.Concat(Enumerable.Repeat("\u4e2d", 100_000)));
        var result = await _inspector.InspectAndStoreAsync(new OneByteAtATimeStream(data), "a.txt", Cap, Key(), CancellationToken.None);
        Assert.Equal(data.Length, result.SizeBytes);
    }

    [Fact]
    public async Task Txt_InvalidUtf8_Rejected() =>
        await AssertRejected([.. "hello "u8, 0xC3, 0x28, .. " world"u8], "bad.txt", FileRejectionCodes.Corrupt);

    [Fact]
    public async Task Txt_TruncatedMultiByteAtEnd_Rejected() =>
        await AssertRejected([.. "hello "u8, 0xE4, 0xB8], "bad.txt", FileRejectionCodes.Corrupt);

    [Fact]
    public async Task Empty_Rejected() =>
        await AssertRejected([], "a.txt", FileRejectionCodes.Empty);

    [Fact]
    public async Task Oversize_StopsEarly_AndDeletesPartial()
    {
        var source = new CountingZeroStream(10L * 1024 * 1024 * 1024, prefix: "%PDF-1.7\n"u8.ToArray());
        var key = Key();

        var ex = await Assert.ThrowsAsync<FileRejectedException>(() =>
            _inspector.InspectAndStoreAsync(source, "huge.pdf", 1024 * 1024, key, CancellationToken.None));

        Assert.Equal(FileRejectionCodes.TooLarge, ex.Code);
        Assert.True(source.Produced < 1024 * 1024 + 1024 * 1024, $"read {source.Produced} bytes");
        Assert.False(await _storage.ExistsAsync(key, CancellationToken.None));
        Assert.Empty(Directory.GetFiles(_root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task ExactlyAtCap_Accepted_OneByteOver_Rejected()
    {
        var atCap = new byte[1000];
        Array.Fill(atCap, (byte)'a');
        var okKey = Key();
        Assert.Equal(1000, (await Inspect(atCap, "a.txt", cap: 1000, key: okKey)).SizeBytes);
        await _storage.DeleteAsync(okKey, CancellationToken.None);

        await AssertRejected(new byte[1001].Select(_ => (byte)'a').ToArray(), "a.txt", FileRejectionCodes.TooLarge, cap: 1000);
    }

    [Fact]
    public async Task Cancellation_MidStream_LeavesNoObject()
    {
        using var cts = new CancellationTokenSource();
        var source = new CountingZeroStream(1L << 32, prefix: "%PDF-1.7\n"u8.ToArray(), onRead: produced =>
        {
            if (produced > 500_000)
            {
                cts.Cancel();
            }
        });
        var key = Key();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _inspector.InspectAndStoreAsync(source, "a.pdf", Cap, key, cts.Token));

        Assert.False(await _storage.ExistsAsync(key, CancellationToken.None));
        Assert.Empty(Directory.GetFiles(_root, "*", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task StorageFailure_PropagatesUnchanged_AndLeavesNoObject()
    {
        var failing = new FileInspector(new ThrowingStorage());
        await Assert.ThrowsAsync<IOException>(() =>
            failing.InspectAndStoreAsync(new MemoryStream(Pdf()), "a.pdf", Cap, Key(), CancellationToken.None));
    }

    [Fact]
    public async Task LargeUpload_DoesNotBufferWholeFile()
    {
        var source = new CountingZeroStream(20L * 1024 * 1024, prefix: "%PDF-1.7\n"u8.ToArray());
        GC.Collect();
        var before = GC.GetTotalAllocatedBytes(precise: true);

        var result = await _inspector.InspectAndStoreAsync(source, "big.pdf", Cap, Key(), CancellationToken.None);

        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;
        Assert.Equal(20L * 1024 * 1024, result.SizeBytes);
        Assert.True(allocated < 8L * 1024 * 1024, $"allocated {allocated}");
    }

    [Fact]
    public async Task Docx_EncryptedEntry_RejectedAsCorrupt()
    {
        var data = DocxBytes();
        PatchEntry(data, "word/document.xml", flagsOr: 0x0001);
        await AssertRejected(data, "enc.docx", FileRejectionCodes.Corrupt);
    }

    [Fact]
    public async Task Docx_UnknownCompressionMethod_RejectedAsCorrupt()
    {
        var data = DocxBytes();
        PatchEntry(data, "word/document.xml", method: 99);
        await AssertRejected(data, "method.docx", FileRejectionCodes.Corrupt);
    }

    [Fact]
    public async Task Docx_TruncatedDeflateStream_RejectedAsCorrupt()
    {
        var data = DocxBytes(zip =>
        {
            Write(zip, "[Content_Types].xml", "<Types/>");
            var rnd = new Random(7);
            var text = string.Concat(Enumerable.Range(0, 20_000).Select(_ => rnd.Next().ToString("x")));
            Write(zip, "word/document.xml", "<w:document>" + text + "</w:document>");
        }, includeWordEntries: false);
        // Keep the declared sizes but zero the tail of the compressed bytes: the deflate stream ends early.
        var (start, length) = LocateData(data, "word/document.xml");
        Array.Clear(data, start + 1000, length - 1000);
        await AssertRejected(data, "trunc.docx", FileRejectionCodes.Corrupt);
    }

    [Fact]
    public async Task Docx_PatchedEocdEntryCount_VersusRealCentralDirectory_RejectedWithoutException()
    {
        var data = DocxBytes(zip =>
        {
            for (var i = 0; i < 1500; i++)
            {
                zip.CreateEntry($"word/parts/p{i}.xml").Open().Dispose();
            }
        });
        var eocd = data.AsSpan().LastIndexOf(new byte[] { 0x50, 0x4B, 0x05, 0x06 });
        BitConverter.TryWriteBytes(data.AsSpan(eocd + 8), (ushort)3);
        BitConverter.TryWriteBytes(data.AsSpan(eocd + 10), (ushort)3);

        await AssertRejected(data, "lie.docx", FileRejectionCodes.Corrupt);
    }

    [Fact]
    public async Task Docx_Zip64Markers_RejectedWithoutExceptionOrLargeAllocation()
    {
        var data = DocxBytes();
        var eocd = data.AsSpan().LastIndexOf(new byte[] { 0x50, 0x4B, 0x05, 0x06 });
        BitConverter.TryWriteBytes(data.AsSpan(eocd + 8), ushort.MaxValue);
        BitConverter.TryWriteBytes(data.AsSpan(eocd + 10), ushort.MaxValue);
        BitConverter.TryWriteBytes(data.AsSpan(eocd + 12), uint.MaxValue);
        BitConverter.TryWriteBytes(data.AsSpan(eocd + 16), uint.MaxValue);
        GC.Collect();
        var before = GC.GetTotalAllocatedBytes(precise: true);

        await AssertRejected(data, "zip64.docx", FileRejectionCodes.Corrupt);

        Assert.True(GC.GetTotalAllocatedBytes(precise: true) - before < 8L * 1024 * 1024);
    }

    [Fact]
    public async Task Docx_EntryWithZeroCompressedLengthButContent_RejectedAsCorrupt()
    {
        var data = DocxBytes(zip =>
        {
            using var s = zip.CreateEntry("word/media/a.bin", CompressionLevel.NoCompression).Open();
            s.Write(new byte[1000]);
        });
        PatchDeclaredUncompressedSize(data, "word/media/a.bin", 1000, alsoCompressed: 0);
        await AssertRejected(data, "zero.docx", FileRejectionCodes.Corrupt);
    }

    [Fact]
    public async Task Docx_TinyHighlyCompressibleEntry_IsNotAFalsePositive()
    {
        var data = DocxBytes(zip =>
        {
            Write(zip, "[Content_Types].xml", "<Types/>");
            Write(zip, "word/document.xml", "<w:document>" + new string('a', 5000) + "</w:document>");
        }, includeWordEntries: false);
        var result = await Inspect(data, "tiny.docx");
        Assert.Equal(DetectedFileType.Docx, result.Type);
    }

    [Fact]
    public async Task FailingDelete_DoesNotMaskTheOriginalRejection()
    {
        var inspector = new FileInspector(new DeleteThrowsStorage(new InvalidOperationException("boom")));
        var ex = await Assert.ThrowsAsync<FileRejectedException>(() =>
            inspector.InspectAndStoreAsync(new MemoryStream([.. "hello"u8, 0, .. "world"u8]), "a.txt", Cap, Key(), CancellationToken.None));
        Assert.Equal(FileRejectionCodes.ContentMismatch, ex.Code);
    }

    private sealed class DeleteThrowsStorage(Exception toThrow) : IFileStorageService
    {
        public Task SaveAsync(string key, Stream content, CancellationToken ct)
        {
            var buffer = new byte[4096];
            while (content.Read(buffer, 0, buffer.Length) > 0)
            {
            }

            return Task.CompletedTask;
        }

        public Task<Stream> OpenReadAsync(string key, CancellationToken ct) => throw new FileNotFoundException();
        public Task DeleteAsync(string key, CancellationToken ct) => throw toThrow;
        public Task<bool> ExistsAsync(string key, CancellationToken ct) => Task.FromResult(false);
    }

    private static (int Start, int Length) LocateData(byte[] zip, string entryName)
    {
        var name = Encoding.ASCII.GetBytes(entryName);
        for (var i = 0; i < zip.Length - 30; i++)
        {
            if (zip[i] == 0x50 && zip[i + 1] == 0x4b && zip[i + 2] == 0x03 && zip[i + 3] == 0x04
                && BitConverter.ToUInt16(zip, i + 26) == name.Length && zip.AsSpan(i + 30, name.Length).SequenceEqual(name))
            {
                return (i + 30 + name.Length + BitConverter.ToUInt16(zip, i + 28), (int)BitConverter.ToUInt32(zip, i + 18));
            }
        }

        throw new InvalidOperationException("entry not found");
    }

    /// <summary>Patches the general-purpose flags and/or the compression method in both the local and central headers.</summary>
    private static void PatchEntry(byte[] zip, string entryName, ushort flagsOr = 0, ushort? method = null)
    {
        var name = Encoding.ASCII.GetBytes(entryName);
        for (var i = 0; i < zip.Length - 46; i++)
        {
            var local = zip[i] == 0x50 && zip[i + 1] == 0x4b && zip[i + 2] == 0x03 && zip[i + 3] == 0x04;
            var central = zip[i] == 0x50 && zip[i + 1] == 0x4b && zip[i + 2] == 0x01 && zip[i + 3] == 0x02;
            if (!local && !central)
            {
                continue;
            }

            var (flagsAt, methodAt, nameLengthAt, nameAt) = local ? (6, 8, 26, 30) : (8, 10, 28, 46);
            if (BitConverter.ToUInt16(zip, i + nameLengthAt) != name.Length || !zip.AsSpan(i + nameAt, name.Length).SequenceEqual(name))
            {
                continue;
            }

            BitConverter.TryWriteBytes(zip.AsSpan(i + flagsAt), (ushort)(BitConverter.ToUInt16(zip, i + flagsAt) | flagsOr));
            if (method is { } m)
            {
                BitConverter.TryWriteBytes(zip.AsSpan(i + methodAt), m);
            }
        }
    }

    private static void PatchDeclaredUncompressedSize(byte[] zip, string entryName, long size, long alsoCompressed)
    {
        // Central directory header: sig 0x02014b50; compressed size at +20, uncompressed at +24, name length at +28.
        var nameBytes = Encoding.ASCII.GetBytes(entryName);
        for (var i = 0; i < zip.Length - 46; i++)
        {
            if (zip[i] == 0x50 && zip[i + 1] == 0x4b && zip[i + 2] == 0x01 && zip[i + 3] == 0x02)
            {
                var nameLength = BitConverter.ToUInt16(zip, i + 28);
                if (nameLength == nameBytes.Length && zip.AsSpan(i + 46, nameLength).SequenceEqual(nameBytes))
                {
                    BitConverter.TryWriteBytes(zip.AsSpan(i + 20), (uint)alsoCompressed);
                    BitConverter.TryWriteBytes(zip.AsSpan(i + 24), (uint)size);
                    return;
                }
            }
        }

        throw new InvalidOperationException("entry not found");
    }

    private sealed class OneByteAtATimeStream(byte[] data) : Stream
    {
        private int _pos;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => _pos; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_pos >= data.Length || buffer.Length == 0)
            {
                return 0;
            }

            buffer[0] = data[_pos++];
            return 1;
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(Read(buffer.Span));

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class CountingZeroStream(long length, byte[] prefix, Action<long>? onRead = null) : Stream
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
            for (var i = 0; i < n; i++)
            {
                var index = Produced + i;
                buffer[i] = index < prefix.Length ? prefix[index] : (byte)'a';
            }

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

    private sealed class ThrowingStorage : IFileStorageService
    {
        public Task SaveAsync(string key, Stream content, CancellationToken ct) => throw new IOException("disk full");
        public Task<Stream> OpenReadAsync(string key, CancellationToken ct) => throw new FileNotFoundException();
        public Task DeleteAsync(string key, CancellationToken ct) => Task.CompletedTask;
        public Task<bool> ExistsAsync(string key, CancellationToken ct) => Task.FromResult(false);
    }
}
