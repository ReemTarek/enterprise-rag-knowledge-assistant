using System.IO.Compression;

namespace EnterpriseRag.Infrastructure.Storage;

/// <summary>Opens zip entries with a cap on the bytes they really inflate to (never on the declared size).</summary>
public static class ZipEntryReader
{
    /// <summary>
    /// Returns a read-only stream over the entry that throws <see cref="InflatedSizeLimitException"/> once more than
    /// <paramref name="maxInflatedBytes"/> have been produced. The caller disposes it (which disposes the entry stream).
    /// </summary>
    public static Stream OpenBounded(ZipArchiveEntry entry, long maxInflatedBytes)
    {
        ArgumentNullException.ThrowIfNull(entry);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxInflatedBytes);
        return new BoundedReadStream(entry.Open(), maxInflatedBytes);
    }
}
