using System.Security.Cryptography;
using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Domain.Documents;

namespace EnterpriseRag.Application.Tests.Fakes;

/// <summary>
/// In-memory object store. Writes chunk by chunk (so a cancelled or failing write leaves a PARTIAL object behind, like a
/// non-atomic store would) and honours cancellation between chunks. Failures can be injected per operation.
/// </summary>
public sealed class FakeFileStorage : IFileStorageService
{
    public Dictionary<string, byte[]> Objects { get; } = new(StringComparer.Ordinal);

    public List<string> SavedKeys { get; } = [];

    public List<string> DeletedKeys { get; } = [];

    public Exception? SaveFailure { get; set; }

    public Exception? OpenFailure { get; set; }

    /// <summary>Delete fails with this exception for every key in <see cref="DeleteFailureKeys"/> (all keys when empty).</summary>
    public Exception? DeleteFailure { get; set; }

    public HashSet<string> DeleteFailureKeys { get; } = new(StringComparer.Ordinal);

    public async Task SaveAsync(string key, Stream content, CancellationToken ct)
    {
        SavedKeys.Add(key);
        Objects[key] = [];
        var buffer = new byte[4];
        using var written = new MemoryStream();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var read = await content.ReadAsync(buffer, ct);
            if (read == 0)
            {
                break;
            }

            written.Write(buffer, 0, read);
            Objects[key] = written.ToArray(); // partial object visible while writing
            if (SaveFailure is not null)
            {
                throw SaveFailure;
            }
        }
    }

    public Task<Stream> OpenReadAsync(string key, CancellationToken ct)
    {
        if (OpenFailure is not null)
        {
            throw OpenFailure;
        }

        return Objects.TryGetValue(key, out var bytes)
            ? Task.FromResult<Stream>(new MemoryStream(bytes, writable: false))
            : throw new FileNotFoundException("Object not found.");
    }

    public Task DeleteAsync(string key, CancellationToken ct)
    {
        if (DeleteFailure is not null && (DeleteFailureKeys.Count == 0 || DeleteFailureKeys.Contains(key)))
        {
            throw DeleteFailure;
        }

        DeletedKeys.Add(key);
        Objects.Remove(key);
        return Task.CompletedTask;
    }

    public Task<bool> ExistsAsync(string key, CancellationToken ct) => Task.FromResult(Objects.ContainsKey(key));
}

/// <summary>
/// Simulates the real inspector: streams the content into <see cref="FakeFileStorage"/> under the given key, hashing it.
/// When configured to fail it deliberately LEAVES the (partial) object behind, so the tests prove that the handler's
/// own compensation removes it.
/// </summary>
public sealed class FakeFileInspector(FakeFileStorage storage) : IFileInspector
{
    public DetectedFileType Type { get; set; } = DetectedFileType.Pdf;

    /// <summary>Thrown after the content has been written to storage.</summary>
    public Exception? Failure { get; set; }

    /// <summary>Overrides the computed SHA-256 (e.g. to force a duplicate).</summary>
    public string? Sha256Override { get; set; }

    public List<(string DeclaredFileName, long MaxBytes, string StorageKey)> Calls { get; } = [];

    public async Task<FileInspectionResult> InspectAndStoreAsync(
        Stream content, string declaredFileName, long maxBytes, string storageKey, CancellationToken ct)
    {
        Calls.Add((declaredFileName, maxBytes, storageKey));
        await storage.SaveAsync(storageKey, content, ct);
        if (Failure is not null)
        {
            throw Failure;
        }

        var bytes = storage.Objects[storageKey];
        var sha = Sha256Override ?? Convert.ToHexStringLower(SHA256.HashData(bytes));
        return new FileInspectionResult(Type, sha, bytes.LongLength);
    }
}

public sealed class FakeFileScanner : IFileScanner
{
    public Exception? Failure { get; set; }

    /// <summary>Runs during the scan: lets a test interleave a "concurrent request" after the duplicate check.</summary>
    public Action? OnScan { get; set; }

    public List<string> ScannedKeys { get; } = [];

    public Task ScanAsync(string storageKey, CancellationToken ct)
    {
        ScannedKeys.Add(storageKey);
        OnScan?.Invoke();
        return Failure is null ? Task.CompletedTask : throw Failure;
    }
}

/// <summary>A stream that cancels <paramref name="cts"/> once <paramref name="cancelAfterBytes"/> bytes have been read.</summary>
public sealed class CancellingStream(byte[] data, int cancelAfterBytes, CancellationTokenSource cts) : MemoryStream(data, writable: false)
{
    public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
    {
        if (Position >= cancelAfterBytes)
        {
            await cts.CancelAsync();
        }

        return await base.ReadAsync(buffer, cancellationToken);
    }
}
