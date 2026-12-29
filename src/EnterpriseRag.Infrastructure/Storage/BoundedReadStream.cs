namespace EnterpriseRag.Infrastructure.Storage;

/// <summary>
/// Thrown when a stream yields more bytes than its cap. Derives from <see cref="IOException"/>
/// (<see cref="InvalidDataException"/> is sealed), so callers that already treat IO/data errors as a corrupt file also
/// cover it; the message never contains content.
/// </summary>
public sealed class InflatedSizeLimitException(long limit)
    : IOException($"The stream exceeded the limit of {limit} bytes.")
{
    public long Limit { get; } = limit;
}

/// <summary>
/// Read-only wrapper that counts the bytes actually produced and throws <see cref="InflatedSizeLimitException"/> on the
/// read that would pass <c>maxBytes</c>. Used on inflating zip entries: declared sizes are attacker-controlled, real
/// output is what is bounded. Never reads more than one byte past the cap from the inner stream.
/// </summary>
public sealed class BoundedReadStream(Stream inner, long maxBytes) : Stream
{
    private long _total;

    public override bool CanRead => true;
    public override bool CanSeek => false;
    public override bool CanWrite => false;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => _total; set => throw new NotSupportedException(); }
    public override void Flush() { }
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();
    public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();

    public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

    public override int Read(Span<byte> buffer)
    {
        var n = inner.Read(Clamp(buffer));
        return Account(n);
    }

    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var n = await inner.ReadAsync(Clamp(buffer), cancellationToken);
        return Account(n);
    }

    public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            inner.Dispose();
        }

        base.Dispose(disposing);
    }

    public override async ValueTask DisposeAsync()
    {
        await inner.DisposeAsync();
        await base.DisposeAsync();
    }

    private Span<byte> Clamp(Span<byte> buffer) => buffer[..ClampLength(buffer.Length)];

    private Memory<byte> Clamp(Memory<byte> buffer) => buffer[..ClampLength(buffer.Length)];

    // At most one byte beyond the cap: that byte is what proves the entry is too large.
    private int ClampLength(int length) => (int)Math.Min(length, maxBytes - _total + 1);

    private int Account(int n)
    {
        _total += n;
        if (_total > maxBytes)
        {
            throw new InflatedSizeLimitException(maxBytes);
        }

        return n;
    }
}
