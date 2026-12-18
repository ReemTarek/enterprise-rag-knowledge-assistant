using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Security;
using EnterpriseRag.Domain.KnowledgeBases;

namespace EnterpriseRag.Application.Documents;

public sealed record GetDocumentQuery(Guid KnowledgeBaseId, Guid DocumentId);

/// <summary>Document details with every version, newest first (Viewer and up).</summary>
public sealed class GetDocumentHandler(IAppDbContext db, IAsyncQueryExecutor query, IAccessPolicy policy)
{
    public async Task<DocumentDto> HandleAsync(GetDocumentQuery request, CancellationToken ct)
    {
        await policy.RequireKnowledgeBaseAsync(request.KnowledgeBaseId, KnowledgeBaseRole.Viewer, ct);
        var document = await DocumentRules.RequireDocumentAsync(db, query, request.KnowledgeBaseId, request.DocumentId, ct);
        return DocumentDto.From(document, includeVersions: true);
    }
}
