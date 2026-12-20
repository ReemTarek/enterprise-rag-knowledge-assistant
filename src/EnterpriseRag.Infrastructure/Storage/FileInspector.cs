using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Domain.Documents;

namespace EnterpriseRag.Infrastructure.Storage;

/// <summary>
/// Single-pass upload validation. The request stream is wrapped in a tee that counts, hashes and (for text) validates
/// every byte while <see cref="IFileStorageService.SaveAsync"/> consumes it, so nothing is buffered and the size cap is
/// enforced on the bytes actually read, never on Content-Length. DOCX files get a second, bounded look at the stored
/// object (central directory only; entries are never decompressed beyond a small bounded sniff). Any failure deletes
/// the partial object before the exception leaves.
/// </summary>
/// <remarks>
/// Rejection codes: unknown extension -> <c>unsupported_type</c>; leading bytes that do not match the extension, a NUL byte
/// in text, or a zip that is not a Word package -> <c>content_mismatch</c>; invalid UTF-8, an unreadable zip, too many zip
/// entries or an expansion ratio above 100 -> <c>corrupt</c>; more bytes than the cap, or a zip declaring more than 200 MB
/// uncompressed -> <c>too_large</c>; no bytes -> <c>empty</c>. A PDF is accepted on its <c>%PDF-</c> magic only (no
/// parsing; downstream extraction must cope with malformed PDFs).
/// </remarks>
public sealed class FileInspector(IFileStorageService storage) : IFileInspector
{
    public const int MaxZipEntries = 1000;
    public const long MaxZipUncompressedBytes = 200L * 1024 * 1024;
    public const int MaxZipRatio = 100;
    private const int HeaderLength = 8;
    private const int MaxEocdSearch = 65_557;
    private const int SniffBytes = 64 * 1024;
    // The ratio rule targets bombs; small entries (a repetitive XML part) legitimately compress above 100:1 and are bounded by the totals anyway.
    private const long RatioCheckMinLength = 1024 * 1024;
    private const uint MaxCentralDirectoryBytes = 1024 * 1024;

    private static readonly byte[] PdfMagic = "%PDF-"u8.ToArray();
    private static readonly byte[] ZipMagic = [0x50, 0x4B, 0x03, 0x04];

    public async Task<FileInspectionResult> InspectAndStoreAsync(
        Stream content, string declaredFileName, long maxBytes, string storageKey, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        var type = TypeFromExtension(declaredFileName)
            ?? throw new FileRejectedException(FileRejectionCodes.UnsupportedType);

        var header = new byte[HeaderLength];
        var headerLength = 0;
        while (headerLength < HeaderLength)
        {
            var n = await content.ReadAsync(header.AsMemory(headerLength), ct);
            if (n == 0)
            {
                break;
            }

            headerLength += n;
        }

        if (headerLength == 0)
        {
            throw new FileRejectedException(FileRejectionCodes.Empty);
        }

        var magic = type switch
        {
            DetectedFileType.Pdf => header.AsSpan(0, headerLength).StartsWith(PdfMagic),
            DetectedFileType.Docx => header.AsSpan(0, headerLength).StartsWith(ZipMagic),
            _ => true,
        };
        if (!magic)
        {
            throw new FileRejectedException(FileRejectionCodes.ContentMismatch);
        }

        using var tee = new InspectingStream(content, header.AsMemory(0, headerLength), type, maxBytes);
        try
        {
            await storage.SaveAsync(storageKey, tee, ct);
            tee.Complete();
            if (type == DetectedFileType.Docx)
            {
                await ValidateDocxAsync(storageKey, ct);
            }

            return new FileInspectionResult(type, tee.HashHex(), tee.Total);
        }
        catch (Exception ex)
        {
            await DeleteQuietlyAsync(storageKey);
            if (tee.Rejection is { } rejection && !ReferenceEquals(rejection, ex))
            {
                throw rejection; // a storage adapter may wrap what the tee threw; the rejection is the real cause
            }

            throw;
        }
    }

    private async Task DeleteQuietlyAsync(string key)
    {
        try
        {
            await storage.DeleteAsync(key, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // best effort: the upload handler issues its own compensating delete, and the purge job sweeps leftovers
        }
    }

    private static DetectedFileType? TypeFromExtension(string? fileName)
    {
        if (string.IsNullOrEmpty(fileName))
        {
            return null;
        }

        var dot = fileName.LastIndexOf('.');
        if (dot < 0)
        {
            return null;
        }

        return fileName.AsSpan(dot + 1).ToString().ToLowerInvariant() switch
        {
            "pdf" => DetectedFileType.Pdf,
            "docx" => DetectedFileType.Docx,
            "txt" => DetectedFileType.Txt,
            _ => null,
        };
    }

    private async Task ValidateDocxAsync(string key, CancellationToken ct)
    {
        await using var stored = await storage.OpenReadAsync(key, ct);
        Stream seekable = stored;
        FileStream? spool = null;
        try
        {
            if (!stored.CanSeek)
            {
                // Non-seekable adapters (S3): spool to a temp file, never to memory. Bounded by the size cap.
                var spoolOptions = new FileStreamOptions
                {
                    Mode = FileMode.CreateNew,
                    Access = FileAccess.ReadWrite,
                    Share = FileShare.None,
                    BufferSize = 81920,
                    Options = FileOptions.DeleteOnClose | FileOptions.Asynchronous,
                };
                if (!OperatingSystem.IsWindows())
                {
                    spoolOptions.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
                }

                spool = new FileStream(
                    Path.Combine(Path.GetTempPath(), "rag-" + Guid.NewGuid().ToString("N") + ".tmp"), spoolOptions);
                await stored.CopyToAsync(spool, ct);
                spool.Position = 0;
                seekable = spool;
            }

            ValidateZip(seekable);
        }
        finally
        {
            if (spool is not null)
            {
                await spool.DisposeAsync();
            }
        }
    }

    private static void ValidateZip(Stream zipStream)
    {
        var entryCount = ReadEntryCount(zipStream);
        if (entryCount > MaxZipEntries)
        {
            throw new FileRejectedException(FileRejectionCodes.Corrupt);
        }

        var enumerated = 0;

        zipStream.Position = 0;
        try
        {
            using var zip = new ZipArchive(zipStream, ZipArchiveMode.Read, leaveOpen: true);
            long declaredTotal = 0;
            ZipArchiveEntry? contentTypes = null, document = null;
            foreach (var entry in zip.Entries)
            {
                if (++enumerated > MaxZipEntries)
                {
                    throw new FileRejectedException(FileRejectionCodes.Corrupt);
                }

                declaredTotal += entry.Length;
                if (declaredTotal > MaxZipUncompressedBytes)
                {
                    throw new FileRejectedException(FileRejectionCodes.TooLarge);
                }

                if (entry.Length > 0 && (entry.CompressedLength == 0
                    || (entry.Length >= RatioCheckMinLength && entry.Length / entry.CompressedLength > MaxZipRatio)))
                {
                    throw new FileRejectedException(FileRejectionCodes.Corrupt);
                }

                if (entry.FullName == "[Content_Types].xml")
                {
                    contentTypes = entry;
                }
                else if (entry.FullName == "word/document.xml")
                {
                    document = entry;
                }
            }

            if (contentTypes is null || document is null)
            {
                throw new FileRejectedException(FileRejectionCodes.ContentMismatch);
            }

            Sniff(contentTypes);
            Sniff(document);
        }
        catch (Exception ex) when (ex is InvalidDataException or NotSupportedException or IOException or EndOfStreamException)
        {
            throw new FileRejectedException(FileRejectionCodes.Corrupt);
        }
    }

    /// <summary>Reads a bounded prefix of the entry: proves it inflates, without trusting declared sizes.</summary>
    private static void Sniff(ZipArchiveEntry entry)
    {
        using var s = ZipEntryReader.OpenBounded(entry, SniffBytes);
        var buffer = new byte[SniffBytes];
        var total = 0;
        int n;
        while (total < SniffBytes && (n = s.Read(buffer, total, SniffBytes - total)) > 0)
        {
            total += n;
        }

        if (total == 0)
        {
            throw new FileRejectedException(FileRejectionCodes.ContentMismatch);
        }
    }

    /// <summary>Total entry count from the end-of-central-directory record, read before ZipArchive allocates per entry.</summary>
    private static int ReadEntryCount(Stream zip)
    {
        var length = zip.Length;
        var size = (int)Math.Min(length, MaxEocdSearch);
        var tail = new byte[size];
        zip.Position = length - size;
        zip.ReadExactly(tail);
        for (var i = size - 22; i >= 0; i--)
        {
            if (tail[i] == 0x50 && tail[i + 1] == 0x4B && tail[i + 2] == 0x05 && tail[i + 3] == 0x06)
            {
                var count = BitConverter.ToUInt16(tail, i + 10);
                var directorySize = BitConverter.ToUInt32(tail, i + 12);
                // 0xFFFF / 0xFFFFFFFF are the zip64 markers; a Word package never needs zip64, and an oversized directory is hostile.
                if (count == ushort.MaxValue || directorySize > MaxCentralDirectoryBytes)
                {
                    return int.MaxValue;
                }

                return count;
            }
        }

        throw new FileRejectedException(FileRejectionCodes.Corrupt);
    }

    private sealed class InspectingStream : Stream
    {
        private readonly Stream _inner;
        private readonly ReadOnlyMemory<byte> _prefix;
        private readonly long _maxBytes;
        private readonly IncrementalHash _hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        private readonly Decoder? _decoder;
        private readonly char[] _chars = new char[4096];
        private int _prefixPosition;
        private string? _hex;

        public InspectingStream(Stream inner, ReadOnlyMemory<byte> prefix, DetectedFileType type, long maxBytes)
        {
            _inner = inner;
            _prefix = prefix;
            _maxBytes = maxBytes;
            if (type == DetectedFileType.Txt)
            {
                _decoder = new UTF8Encoding(false, throwOnInvalidBytes: true).GetDecoder();
            }
        }

        public long Total { get; private set; }

        public FileRejectedException? Rejection { get; private set; }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => Total; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            buffer = Clamp(buffer);
            var n = ServePrefix(buffer);
            if (n == 0 && buffer.Length > 0)
            {
                n = _inner.Read(buffer);
            }

            return Account(buffer[..n]);
        }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            buffer = Clamp(buffer);
            var n = ServePrefix(buffer.Span);
            if (n == 0 && buffer.Length > 0)
            {
                n = await _inner.ReadAsync(buffer, cancellationToken);
            }

            return Account(buffer.Span[..n]);
        }

        public string HashHex() => _hex ??= Convert.ToHexStringLower(_hash.GetHashAndReset());

        /// <summary>Called after storage consumed the stream: finishes UTF-8 validation (a truncated sequence is invalid).</summary>
        public void Complete()
        {
            if (_decoder is null)
            {
                return;
            }

            try
            {
                _decoder.GetChars([], _chars, flush: true);
            }
            catch (DecoderFallbackException)
            {
                throw Reject(FileRejectionCodes.Corrupt);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _hash.Dispose();
            }

            base.Dispose(disposing);
        }

        /// <summary>Never read more than one byte beyond the cap: that byte is what proves the file is too large.</summary>
        private Span<byte> Clamp(Span<byte> buffer) =>
            buffer.Length > _maxBytes - Total + 1 ? buffer[..(int)Math.Max(1, _maxBytes - Total + 1)] : buffer;

        private Memory<byte> Clamp(Memory<byte> buffer) =>
            buffer.Length > _maxBytes - Total + 1 ? buffer[..(int)Math.Max(1, _maxBytes - Total + 1)] : buffer;

        private int ServePrefix(Span<byte> buffer)
        {
            if (_prefixPosition >= _prefix.Length)
            {
                return 0;
            }

            var n = Math.Min(buffer.Length, _prefix.Length - _prefixPosition);
            _prefix.Span.Slice(_prefixPosition, n).CopyTo(buffer);
            _prefixPosition += n;
            return n;
        }

        private int Account(ReadOnlySpan<byte> data)
        {
            if (data.Length == 0)
            {
                return 0;
            }

            Total += data.Length;
            if (Total > _maxBytes)
            {
                throw Reject(FileRejectionCodes.TooLarge);
            }

            _hash.AppendData(data);
            if (_decoder is not null)
            {
                if (data.Contains((byte)0))
                {
                    throw Reject(FileRejectionCodes.ContentMismatch);
                }

                try
                {
                    var remaining = data;
                    bool completed;
                    do
                    {
                        _decoder.Convert(remaining, _chars, flush: false, out var used, out _, out completed);
                        remaining = remaining[used..];
                    }
                    while (!completed || remaining.Length > 0);
                }
                catch (DecoderFallbackException)
                {
                    throw Reject(FileRejectionCodes.Corrupt);
                }
            }

            return data.Length;
        }

        private FileRejectedException Reject(string code) => Rejection = new FileRejectedException(code);
    }
}
