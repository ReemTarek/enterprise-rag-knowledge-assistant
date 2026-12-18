using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Security;
using EnterpriseRag.Domain.KnowledgeBases;

namespace EnterpriseRag.Application.Documents;

public sealed record DownloadDocumentVersionQuery(Guid KnowledgeBaseId, Guid DocumentId, Guid VersionId);

/// <summary>
/// Streams one version's file (Viewer and up). Only Uploaded/Processing/Indexed versions are downloadable; any other
/// version, a version of another document and a missing one are the same 404 as a missing document.
/// </summary>
public sealed class DownloadDocumentVersionHandler(
    IAppDbContext db,
    IAsyncQueryExecutor query,
    IAccessPolicy policy,
    IFileStorageService storage,
    IAuditLogger audit)
{
    public async Task<DownloadResult> HandleAsync(DownloadDocumentVersionQuery request, CancellationToken ct)
    {
        await policy.RequireKnowledgeBaseAsync(request.KnowledgeBaseId, KnowledgeBaseRole.Viewer, ct);
        var document = await DocumentRules.RequireDocumentAsync(db, query, request.KnowledgeBaseId, request.DocumentId, ct);
        var version = document.Versions.FirstOrDefault(v => v.Id == request.VersionId && DocumentRules.Downloadable.Contains(v.Status))
                      ?? throw new NotFoundException(NotFoundException.Document);

        Stream content;
        try
        {
            content = await storage.OpenReadAsync(version.StorageKey, ct);
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // The row says Uploaded but the object is gone: report it as a plain 404 and leave a trace (no storage key).
            await audit.LogAsync(AuditActions.DocumentObjectMissing, AuditTargets.Document, document.Id.ToString(),
                new { versionId = version.Id, versionNumber = version.VersionNumber }, ct);
            throw new NotFoundException(NotFoundException.Document);
        }

        try
        {
            await audit.LogAsync(AuditActions.DocumentDownloaded, AuditTargets.Document, document.Id.ToString(),
                new { versionId = version.Id, versionNumber = version.VersionNumber }, ct);
        }
        catch
        {
            await content.DisposeAsync();
            throw;
        }

        return new DownloadResult(content, version.OriginalFileName, version.ContentType, version.SizeBytes);
    }
}
