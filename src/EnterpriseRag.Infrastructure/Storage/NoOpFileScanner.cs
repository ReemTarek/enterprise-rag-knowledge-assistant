using EnterpriseRag.Application.Abstractions;

namespace EnterpriseRag.Infrastructure.Storage;

/// <summary>Default scanner: accepts everything. Documented risk (docs/SECURITY.md): there is no antivirus in Phase 3.</summary>
public sealed class NoOpFileScanner : IFileScanner
{
    public Task ScanAsync(string storageKey, CancellationToken ct) => Task.CompletedTask;
}
