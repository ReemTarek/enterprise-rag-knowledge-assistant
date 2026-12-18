using EnterpriseRag.Application.Abstractions;

namespace EnterpriseRag.Infrastructure.Storage;

/// <summary>
/// Stores objects as files under a root directory. Keys are validated by <see cref="StorageKeyValidator"/> and the
/// resolved path is checked to stay under the root. Writes stream to a temporary sibling file that is flushed to disk and
/// then moved over the target, so readers see either the old or the complete new content and a failed or cancelled write
/// publishes nothing (a crash can leave a <c>*.tmp</c> sibling behind; temp names contain a dot, which keys cannot, so they
/// never collide with a key).
/// </summary>
/// <remarks>
/// Deployment: the root must be outside the web root and the repository, readable and writable only by the service
/// account (the container images create it with mode 0750 owned by the app user).
/// </remarks>
public sealed class LocalFileStorageService : IFileStorageService
{
    private const int BufferSize = 81920;
    private readonly string _root;

    public LocalFileStorageService(string rootPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(rootPath);
        _root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(rootPath));
    }

    public async Task SaveAsync(string key, Stream content, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(content);
        var path = Resolve(key);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);

        var temp = $"{path}.{Guid.NewGuid():N}.tmp";
        try
        {
            await using (var file = new FileStream(
                temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, BufferSize, FileOptions.Asynchronous))
            {
                var buffer = new byte[BufferSize];
                int read;
                while ((read = await content.ReadAsync(buffer.AsMemory(), ct)) > 0)
                {
                    ct.ThrowIfCancellationRequested();
                    await file.WriteAsync(buffer.AsMemory(0, read), ct);
                }

                await file.FlushAsync(ct);
                file.Flush(flushToDisk: true);
            }

            ct.ThrowIfCancellationRequested();
            File.Move(temp, path, overwrite: true);
        }
        catch
        {
            TryDelete(temp);
            throw;
        }
    }

    public Task<Stream> OpenReadAsync(string key, CancellationToken ct)
    {
        var path = Resolve(key);
        ct.ThrowIfCancellationRequested();
        try
        {
            Stream stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete, BufferSize,
                FileOptions.Asynchronous | FileOptions.SequentialScan);
            return Task.FromResult(stream);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            throw new FileNotFoundException("The stored object does not exist.");
        }
    }

    public Task DeleteAsync(string key, CancellationToken ct)
    {
        var path = Resolve(key);
        ct.ThrowIfCancellationRequested();
        try
        {
            File.Delete(path);
        }
        catch (DirectoryNotFoundException)
        {
            // nothing stored under that directory: idempotent
        }

        return Task.CompletedTask;
    }

    public Task<bool> ExistsAsync(string key, CancellationToken ct)
    {
        var path = Resolve(key);
        ct.ThrowIfCancellationRequested();
        return Task.FromResult(File.Exists(path));
    }

    private string Resolve(string key)
    {
        StorageKeyValidator.Validate(key);
        var full = Path.GetFullPath(Path.Combine(_root, key.Replace('/', Path.DirectorySeparatorChar)));
        if (!full.StartsWith(_root + Path.DirectorySeparatorChar, StringComparison.Ordinal))
        {
            throw new ArgumentException("The storage key resolves outside the storage root.", nameof(key));
        }

        return full;
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
