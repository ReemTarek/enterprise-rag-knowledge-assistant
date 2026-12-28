using System.Linq.Expressions;
using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Security;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Domain.KnowledgeBases;

namespace EnterpriseRag.Application.Documents;

/// <param name="Status">Optional filter on the document status (current version, or latest when none is current).</param>
/// <param name="IncludeFailed">
/// Include documents whose only version failed (the empty entry a rejected first upload leaves behind). Off by default,
/// so the total and the paging describe what a user normally sees.
/// </param>
public sealed record ListDocumentsQuery(
    Guid KnowledgeBaseId, int Page, int PageSize, DocumentVersionStatus? Status, bool IncludeFailed = false);

/// <summary>A page of documents plus how many failed first uploads the knowledge base holds (shown or not).</summary>
public sealed record DocumentListResult(
    IReadOnlyList<DocumentDto> Items, int Page, int PageSize, int TotalCount, int FailedCount);

/// <summary>Lists the live documents of a knowledge base (Viewer and up), most recently updated first.</summary>
public sealed class ListDocumentsHandler(IAppDbContext db, IAsyncQueryExecutor query, IAccessPolicy policy)
{
    public async Task<DocumentListResult> HandleAsync(ListDocumentsQuery request, CancellationToken ct)
    {
        await policy.RequireKnowledgeBaseAsync(request.KnowledgeBaseId, KnowledgeBaseRole.Viewer, ct);
        var (page, pageSize, skip) = Paging.Normalize(request.Page, request.PageSize);

        var live = db.Documents.Where(d => d.KnowledgeBaseId == request.KnowledgeBaseId && !d.IsDeleted);
        var failedCount = await query.CountAsync(live.Where(FailedFirstUpload()), ct);

        var documents = live;
        if (!request.IncludeFailed)
        {
            documents = documents.Where(Not(FailedFirstUpload()));
        }

        if (request.Status is { } status)
        {
            documents = documents.Where(HasStatus(status));
        }

        var total = await query.CountAsync(documents, ct);
        var items = await query.ToListAsync(
            documents.OrderByDescending(d => d.UpdatedAt ?? d.CreatedAt).ThenByDescending(d => d.Id).Skip(skip).Take(pageSize),
            ct);

        return new DocumentListResult(items.Select(d => DocumentDto.From(d)).ToList(), page, pageSize, total, failedCount);
    }

    // Mirrors DocumentDto.Status (current version's status, else the latest version's) in a SQL-translatable form.
    private static Expression<Func<Document, bool>> HasStatus(DocumentVersionStatus status) =>
        d => (d.CurrentVersionId != null
                ? d.Versions.Where(v => v.Id == d.CurrentVersionId).Select(v => (DocumentVersionStatus?)v.Status).FirstOrDefault()
                : d.Versions.OrderByDescending(v => v.VersionNumber).Select(v => (DocumentVersionStatus?)v.Status).FirstOrDefault())
             == status;

    // A document whose only version failed to UPLOAD: it has no content hash (nothing was ever stored). A version that was
    // uploaded and then failed processing (no_text, extraction_failed, ...) has a hash and stays in the normal list with its error code.
    private static Expression<Func<Document, bool>> FailedFirstUpload() =>
        d => d.Versions.Count() <= 1 && d.Versions.All(v => v.Status == DocumentVersionStatus.Failed && v.Sha256 == null) && d.Versions.Any();

    private static Expression<Func<Document, bool>> Not(Expression<Func<Document, bool>> inner) =>
        Expression.Lambda<Func<Document, bool>>(Expression.Not(inner.Body), inner.Parameters);
}
