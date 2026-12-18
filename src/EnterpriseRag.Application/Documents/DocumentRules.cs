using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Security;
using EnterpriseRag.Domain.Documents;
using FluentValidation;

namespace EnterpriseRag.Application.Documents;

internal static class DocumentRules
{
    /// <summary>Versions whose file may be served (the object exists and was fully validated).</summary>
    public static readonly IReadOnlySet<DocumentVersionStatus> Downloadable = new HashSet<DocumentVersionStatus>
    {
        DocumentVersionStatus.Uploaded, DocumentVersionStatus.Processing, DocumentVersionStatus.Indexed,
    };

    public static IRuleBuilderOptions<T, string> TitleRules<T>(IRuleBuilder<T, string> rule) =>
        rule.Must(t => t is not null
                       && t.Trim().Length is >= 1 and <= Document.MaxTitleLength
                       && !t.Any(char.IsControl))
            .WithMessage($"Title must be between 1 and {Document.MaxTitleLength} characters without control characters.");

    public static bool IsBase64(string? value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return false;
        }

        Span<byte> buffer = stackalloc byte[64];
        return Convert.TryFromBase64String(value, buffer, out _);
    }

    /// <summary>The allow-list: the declared type comes from the (sanitised) extension and must match the content.</summary>
    public static bool TryGetDeclaredType(string extension, out DetectedFileType type)
    {
        switch (extension)
        {
            case "pdf": type = DetectedFileType.Pdf; return true;
            case "docx": type = DetectedFileType.Docx; return true;
            case "txt": type = DetectedFileType.Txt; return true;
            default: type = default; return false;
        }
    }

    /// <summary>
    /// Loads a live document scoped by knowledge base AND id. Missing, soft-deleted and other-KB documents all throw the
    /// identical <see cref="NotFoundException"/> (no IDOR oracle).
    /// </summary>
    public static async Task<Document> RequireDocumentAsync(
        IAppDbContext db, IAsyncQueryExecutor query, Guid knowledgeBaseId, Guid documentId, CancellationToken ct) =>
        await query.FirstOrDefaultAsync(
            db.Documents.Where(d => d.Id == documentId && d.KnowledgeBaseId == knowledgeBaseId && !d.IsDeleted), ct)
        ?? throw new NotFoundException(NotFoundException.Document);

    /// <summary>
    /// Marks an unfinished (Pending or Uploading) version Failed. A Pending version is treated as an upload that started
    /// and was abandoned (Pending → Uploading → Failed), since the lifecycle has no direct Pending → Failed edge.
    /// Returns false when the version is not unfinished.
    /// </summary>
    public static bool TryFailUnfinishedVersion(Document document, Guid versionId, string errorCode)
    {
        var version = document.Versions.FirstOrDefault(v => v.Id == versionId);
        if (version is null || version.Status is not (DocumentVersionStatus.Pending or DocumentVersionStatus.Uploading))
        {
            return false;
        }

        if (version.Status == DocumentVersionStatus.Pending)
        {
            document.MarkVersionUploading(versionId);
        }

        document.MarkVersionFailed(versionId, errorCode);
        return true;
    }
}
