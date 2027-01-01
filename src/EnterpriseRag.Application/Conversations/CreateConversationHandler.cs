using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Security;
using EnterpriseRag.Domain.Conversations;
using EnterpriseRag.Domain.KnowledgeBases;

namespace EnterpriseRag.Application.Conversations;

/// <summary>
/// Starts an empty conversation (any member, Viewer included). At most <see cref="ConversationLimits.MaxConversationsPerUserPerKb"/> per
/// user and knowledge base; the count and the insert run
/// under one per-(user, knowledge base) lock (<see cref="IAppDbContext.RunSerializedAsync{T}"/>), so any number of parallel creates admit exactly
/// the free places and never overshoot.
/// </summary>
public sealed class CreateConversationHandler(
    IAppDbContext db, IAsyncQueryExecutor query, IAccessPolicy policy, ICurrentUserService currentUser, IDateTimeProvider clock, IAuditLogger audit)
{
    public async Task<ConversationDto> HandleAsync(CreateConversationCommand command, CancellationToken ct)
    {
        var userId = currentUser.RequireUserId();
        await policy.RequireKnowledgeBaseAsync(command.KnowledgeBaseId, KnowledgeBaseRole.Viewer, ct);

        var conversation = await db.RunSerializedAsync(
            $"conversation-create:{userId:N}:{command.KnowledgeBaseId:N}",
            async token =>
            {
                var mine = await query.CountAsync(
                    db.Conversations.Where(c => c.KnowledgeBaseId == command.KnowledgeBaseId && c.OwnerUserId == userId), token);
                if (mine >= ConversationLimits.MaxConversationsPerUserPerKb)
                {
                    throw new CodedConflictException(ConversationCodes.ConversationLimit, "The conversation limit for this knowledge base has been reached.");
                }

                var created = Conversation.Create(command.KnowledgeBaseId, userId, clock.UtcNow);
                db.Add(created);
                await db.SaveChangesAsync(token);
                return created;
            },
            ct);
        await audit.LogAsync(AuditActions.ConversationCreated, AuditTargets.Conversation, conversation.Id.ToString(),
            new { knowledgeBaseId = conversation.KnowledgeBaseId }, ct);
        return ConversationDto.From(conversation, 0);
    }
}
