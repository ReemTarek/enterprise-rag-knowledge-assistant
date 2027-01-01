using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Security;

namespace EnterpriseRag.Application.Conversations;

/// <summary>Hard-deletes the caller's conversation with its messages and source rows (no soft delete: a deleted conversation must not linger).</summary>
public sealed class DeleteConversationHandler(
    IAppDbContext db, IAsyncQueryExecutor query, IAccessPolicy policy, ICurrentUserService currentUser, IAuditLogger audit)
{
    public async Task HandleAsync(DeleteConversationCommand command, CancellationToken ct)
    {
        var userId = currentUser.RequireUserId();
        var conversation = await ConversationRules.RequireOwnedAsync(db, query, policy, command.KnowledgeBaseId, command.ConversationId, userId, ct);

        await db.RemoveConversationAsync(conversation.Id, ct);
        await audit.LogAsync(AuditActions.ConversationDeleted, AuditTargets.Conversation, conversation.Id.ToString(),
            new { knowledgeBaseId = conversation.KnowledgeBaseId }, ct);
    }
}
