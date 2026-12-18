namespace EnterpriseRag.Application.Abstractions;

/// <summary>
/// Private object storage for document files (local disk or S3, chosen by <c>Storage:Provider</c>). Keys are generated
/// by Application (<c>kb/{kbId:N}/{documentId:N}/{versionId:N}</c>, see <c>StorageKeys</c>) and never derived from user
/// input; implementations still validate them (allowed characters, no traversal). All operations stream: Application
/// never buffers whole files and implementations must not either.
/// </summary>
public interface IFileStorageService
{
    /// <summary>
    /// Streams <paramref name="content"/> to <paramref name="key"/>, overwriting atomically (local: temp file + rename;
    /// S3: a single put/multipart upload). On failure or cancellation no complete object is published under the key;
    /// callers still issue a best-effort <see cref="DeleteAsync"/> as compensation.
    /// </summary>
    Task SaveAsync(string key, Stream content, CancellationToken ct);

    /// <summary>Opens the object for streaming reads. The caller disposes the stream. A missing object throws <see cref="FileNotFoundException"/>.</summary>
    Task<Stream> OpenReadAsync(string key, CancellationToken ct);

    /// <summary>Deletes the object. Idempotent: deleting a missing key succeeds.</summary>
    Task DeleteAsync(string key, CancellationToken ct);

    Task<bool> ExistsAsync(string key, CancellationToken ct);
}
