using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Security;
using EnterpriseRag.Domain.KnowledgeBases;

namespace EnterpriseRag.Application.Documents;

public sealed record DeleteDocumentCommand(Guid KnowledgeBaseId, Guid DocumentId);

/// <summary>
/// Soft-deletes a document (Editor and up): it disappears immediately, its finished versions move to Deleting (so the
/// same content can be uploaded again) and the purge removes files and rows after the grace window.
/// </summary>
public sealed class DeleteDocumentHandler(
    IAppDbContext db, IAsyncQueryExecutor query, IAccessPolicy policy, IDateTimeProvider clock, IAuditLogger audit)
{
    public async Task HandleAsync(DeleteDocumentCommand command, CancellationToken ct)
    {
        await policy.RequireKnowledgeBaseAsync(command.KnowledgeBaseId, KnowledgeBaseRole.Editor, ct);
        var document = await DocumentRules.RequireDocumentAsync(db, query, command.KnowledgeBaseId, command.DocumentId, ct);

        document.Delete(clock.UtcNow);
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(AuditActions.DocumentDeleted, AuditTargets.Document, document.Id.ToString(), null, ct);
    }
}
