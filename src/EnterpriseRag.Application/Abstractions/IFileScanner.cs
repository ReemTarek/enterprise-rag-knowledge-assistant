namespace EnterpriseRag.Application.Abstractions;

/// <summary>
/// Malware-scanning extension point, called after a file is stored and before its version becomes <c>Uploaded</c>.
/// The default implementation is a no-op (documented risk: no antivirus in Phase 3). Implementations read the object
/// by key (streaming) and throw <see cref="Common.FileRejectedException"/> with code <c>malware</c> on detection; the
/// upload handler then deletes the object and marks the version failed.
/// </summary>
public interface IFileScanner
{
    Task ScanAsync(string storageKey, CancellationToken ct);
}
