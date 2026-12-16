using System.Linq.Expressions;
using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Security;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Domain.KnowledgeBases;

namespace EnterpriseRag.Application.Documents;

/// <param name="Status">Optional filter on the document status (current version, or latest when none is current).</param>
public sealed record ListDocumentsQuery(Guid KnowledgeBaseId, int Page, int PageSize, DocumentVersionStatus? Status);

/// <summary>Lists the live documents of a knowledge base (Viewer and up), most recently updated first.</summary>
public sealed class ListDocumentsHandler(IAppDbContext db, IAsyncQueryExecutor query, IAccessPolicy policy)
{
    public async Task<PagedResult<DocumentDto>> HandleAsync(ListDocumentsQuery request, CancellationToken ct)
    {
        await policy.RequireKnowledgeBaseAsync(request.KnowledgeBaseId, KnowledgeBaseRole.Viewer, ct);
        var (page, pageSize, skip) = Paging.Normalize(request.Page, request.PageSize);

        var documents = db.Documents.Where(d => d.KnowledgeBaseId == request.KnowledgeBaseId && !d.IsDeleted);
        if (request.Status is { } status)
        {
            documents = documents.Where(HasStatus(status));
        }

        var total = await query.CountAsync(documents, ct);
        var items = await query.ToListAsync(
            documents.OrderByDescending(d => d.UpdatedAt ?? d.CreatedAt).ThenByDescending(d => d.Id).Skip(skip).Take(pageSize),
            ct);

        return new PagedResult<DocumentDto>(items.Select(d => DocumentDto.From(d)).ToList(), page, pageSize, total);
    }

    // Mirrors DocumentDto.Status (current version's status, else the latest version's) in a SQL-translatable form.
    private static Expression<Func<Document, bool>> HasStatus(DocumentVersionStatus status) =>
        d => (d.CurrentVersionId != null
                ? d.Versions.Where(v => v.Id == d.CurrentVersionId).Select(v => (DocumentVersionStatus?)v.Status).FirstOrDefault()
                : d.Versions.OrderByDescending(v => v.VersionNumber).Select(v => (DocumentVersionStatus?)v.Status).FirstOrDefault())
             == status;
}
