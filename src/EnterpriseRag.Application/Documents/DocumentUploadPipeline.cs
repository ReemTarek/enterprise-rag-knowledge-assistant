using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Application.Documents;

/// <summary>
/// The upload state machine shared by first uploads and new versions. Steps:
/// <list type="number">
/// <item>Add the version (Pending) and save — the row exists before any byte is stored, so no object can ever exist
/// without a row that the purge can find.</item>
/// <item>Mark Uploading and save.</item>
/// <item>Inspect and store (streaming; see <see cref="IFileInspector"/>), then require the detected type to equal the
/// type declared by the extension.</item>
/// <item>Duplicate check (same SHA-256 active in the KB) — fast path for the 409.</item>
/// <item>Scan, mark Uploaded (moves <c>CurrentVersionId</c>) and save. This save is not cancellable by the client: the
/// object is complete, and an ambiguous cancelled commit followed by a compensating delete could otherwise leave an
/// Uploaded version without its object. The per-KB unique index on (KnowledgeBaseId, Sha256) for Uploaded versions is the
/// backstop for concurrent duplicates: losing the race surfaces as <see cref="ConflictException"/>.</item>
/// </list>
/// Compensation: ANY failure after step 1 deletes the object (best effort, <see cref="CancellationToken.None"/>), marks
/// the version Failed with a stable code (rejection code, <c>duplicate</c>, <c>conflict</c>, <c>cancelled</c>,
/// <c>storage_error</c>) on a freshly queried document (the EF port clears its tracker after a conflict), audits
/// <c>document.upload_failed</c> and rethrows — the original exception, or a <see cref="DuplicateDocumentException"/>
/// when a conflict turns out to be a concurrent duplicate. What compensation cannot fix (e.g. the database is down) is
/// left in Pending/Uploading and swept by the purge after the grace window.
/// </summary>
internal sealed class DocumentUploadPipeline(
    IAppDbContext db,
    IAsyncQueryExecutor query,
    IFileInspector inspector,
    IFileScanner scanner,
    IFileStorageService storage,
    StorageOptions options,
    IDateTimeProvider clock,
    IAuditLogger audit)
{
    private static readonly DocumentVersionStatus[] ActiveStatuses =
        [DocumentVersionStatus.Uploaded, DocumentVersionStatus.Processing, DocumentVersionStatus.Indexed];

    /// <summary>Sanitises the client file name and resolves the declared type; disallowed extensions are rejected up front.</summary>
    public static (SanitizedFileName Name, DetectedFileType Type) PrepareFile(string? fileName)
    {
        var name = FileNameSanitizer.Sanitize(fileName);
        return DocumentRules.TryGetDeclaredType(name.Extension, out var type)
            ? (name, type)
            : throw new FileRejectedException(FileRejectionCodes.UnsupportedType);
    }

    public async Task<DocumentDto> RunAsync(
        Document document, bool isNewDocument, SanitizedFileName name, DetectedFileType declaredType, Stream content,
        CancellationToken ct)
    {
        var versionId = Guid.CreateVersion7();
        var key = StorageKeys.For(document.KnowledgeBaseId, document.Id, versionId);
        var version = document.AddVersion(name.Name, declaredType, key, clock.UtcNow);
        version.Id = versionId;
        if (isNewDocument)
        {
            db.Add(document);
        }

        await db.SaveChangesAsync(ct);

        var knowledgeBaseId = document.KnowledgeBaseId;
        var documentId = document.Id;
        var versionNumber = version.VersionNumber;
        string? sha256 = null;
        try
        {
            document.MarkVersionUploading(versionId);
            await db.SaveChangesAsync(ct);

            var inspected = await inspector.InspectAndStoreAsync(content, name.Name, options.MaxFileSizeBytes, key, ct);
            if (inspected.Type != declaredType)
            {
                throw new FileRejectedException(FileRejectionCodes.ContentMismatch);
            }

            sha256 = inspected.Sha256Hex.ToLowerInvariant();
            if (await FindActiveDuplicateAsync(knowledgeBaseId, sha256, ct) is { } existingId)
            {
                throw new DuplicateDocumentException(existingId);
            }

            await scanner.ScanAsync(key, ct);

            document.MarkVersionUploaded(versionId, sha256, inspected.SizeBytes);
            await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex)
        {
            var failure = ex;
            if (ex is ConflictException and not DuplicateDocumentException && sha256 is not null
                && await TryFindDuplicateAfterConflictAsync(knowledgeBaseId, sha256) is { } existingId)
            {
                failure = new DuplicateDocumentException(existingId);
            }

            await CompensateAsync(knowledgeBaseId, documentId, versionId, versionNumber, key, ErrorCodeFor(failure));
            if (ReferenceEquals(failure, ex))
            {
                throw;
            }

            throw failure;
        }

        await audit.LogAsync(AuditActions.DocumentUploaded, AuditTargets.Document, documentId.ToString(),
            new { versionId, versionNumber, sizeBytes = version.SizeBytes, type = declaredType.ToString() }, ct);
        return DocumentDto.From(document);
    }

    private static string ErrorCodeFor(Exception ex) => ex switch
    {
        FileRejectedException rejected => rejected.Code,
        DuplicateDocumentException => "duplicate",
        ConflictException => "conflict",
        OperationCanceledException => "cancelled",
        _ => "storage_error",
    };

    private Task<Guid?> FindActiveDuplicateAsync(Guid knowledgeBaseId, string sha256, CancellationToken ct) =>
        query.FirstOrDefaultAsync(
            db.Documents
                .Where(d => d.KnowledgeBaseId == knowledgeBaseId && !d.IsDeleted
                            && d.Versions.Any(v => v.Sha256 == sha256 && ActiveStatuses.Contains(v.Status)))
                .Select(d => (Guid?)d.Id),
            ct);

    private async Task<Guid?> TryFindDuplicateAfterConflictAsync(Guid knowledgeBaseId, string sha256)
    {
        try
        {
            return await FindActiveDuplicateAsync(knowledgeBaseId, sha256, CancellationToken.None);
        }
        catch (Exception)
        {
            return null; // keep the original conflict
        }
    }

    private async Task CompensateAsync(
        Guid knowledgeBaseId, Guid documentId, Guid versionId, int versionNumber, string key, string errorCode)
    {
        try
        {
            await storage.DeleteAsync(key, CancellationToken.None);
        }
        catch (Exception)
        {
            // Best effort: the version is marked Failed below; a leftover object of a failed version is an accepted,
            // documented gap (no user-visible effect: Failed versions are never downloadable).
        }

        try
        {
            // Re-query: after a conflict the EF port has cleared its change tracker, so the old instance is detached.
            var document = await query.FirstOrDefaultAsync(
                db.Documents.Where(d => d.Id == documentId && d.KnowledgeBaseId == knowledgeBaseId), CancellationToken.None);
            if (document is not null && DocumentRules.TryFailUnfinishedVersion(document, versionId, errorCode))
            {
                await db.SaveChangesAsync(CancellationToken.None);
            }
        }
        catch (Exception)
        {
            // Best effort: an unfinished version is swept by the purge ("abandoned") after the grace window.
        }

        try
        {
            await audit.LogAsync(AuditActions.DocumentUploadFailed, AuditTargets.Document, documentId.ToString(),
                new { versionId, versionNumber, code = errorCode }, CancellationToken.None);
        }
        catch (Exception)
        {
            // Never mask the original failure with an audit failure.
        }
    }
}
