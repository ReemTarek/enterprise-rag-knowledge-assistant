using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Security;
using EnterpriseRag.Domain.Conversations;
using EnterpriseRag.Domain.KnowledgeBases;

namespace EnterpriseRag.Application.Conversations;

/// <summary>
/// Starts an empty conversation (any member, Viewer included). At most <see cref="ConversationLimits.MaxConversationsPerUserPerKb"/> per
/// user and knowledge base; the check and the insert are not one transaction, so a perfectly simultaneous double create may overshoot by one.
/// </summary>
public sealed class CreateConversationHandler(
    IAppDbContext db, IAsyncQueryExecutor query, IAccessPolicy policy, ICurrentUserService currentUser, IDateTimeProvider clock, IAuditLogger audit)
{
    public async Task<ConversationDto> HandleAsync(CreateConversationCommand command, CancellationToken ct)
    {
        var userId = currentUser.RequireUserId();
        await policy.RequireKnowledgeBaseAsync(command.KnowledgeBaseId, KnowledgeBaseRole.Viewer, ct);

        var mine = await query.CountAsync(
            db.Conversations.Where(c => c.KnowledgeBaseId == command.KnowledgeBaseId && c.OwnerUserId == userId), ct);
        if (mine >= ConversationLimits.MaxConversationsPerUserPerKb)
        {
            throw new CodedConflictException(ConversationCodes.ConversationLimit, "The conversation limit for this knowledge base has been reached.");
        }

        var conversation = Conversation.Create(command.KnowledgeBaseId, userId, clock.UtcNow);
        db.Add(conversation);
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(AuditActions.ConversationCreated, AuditTargets.Conversation, conversation.Id.ToString(),
            new { knowledgeBaseId = conversation.KnowledgeBaseId }, ct);
        return ConversationDto.From(conversation, 0);
    }
}
