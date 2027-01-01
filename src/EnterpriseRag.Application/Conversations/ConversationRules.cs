using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Security;
using EnterpriseRag.Domain.Conversations;
using EnterpriseRag.Domain.KnowledgeBases;
using FluentValidation;

namespace EnterpriseRag.Application.Conversations;

internal static class ConversationRules
{
    /// <summary>
    /// Membership first (any role; missing, soft-deleted and non-member knowledge bases and former members all give the same not-found
    /// answer), then the conversation, filtered by id, knowledge base AND owner. A missing conversation, someone else's, one in another
    /// knowledge base: the identical <see cref="NotFoundException"/>. Not the knowledge base Owner, not an administrator: only the author.
    /// </summary>
    public static async Task<Conversation> RequireOwnedAsync(
        IAppDbContext db, IAsyncQueryExecutor query, IAccessPolicy policy, Guid knowledgeBaseId, Guid conversationId, Guid userId, CancellationToken ct)
    {
        await policy.RequireKnowledgeBaseAsync(knowledgeBaseId, KnowledgeBaseRole.Viewer, ct);
        return await query.FirstOrDefaultAsync(
                   db.Conversations.Where(c => c.Id == conversationId && c.KnowledgeBaseId == knowledgeBaseId && c.OwnerUserId == userId), ct)
               ?? throw new NotFoundException(NotFoundException.Conversation);
    }

    public static IRuleBuilderOptions<T, string> TitleRules<T>(IRuleBuilder<T, string> rule) =>
        rule.Must(t => t is not null && t.Trim().Length is >= 1 and <= Conversation.MaxTitleLength)
            .WithMessage($"Title must be between 1 and {Conversation.MaxTitleLength} characters.");

    public static Task<int> CountMessagesAsync(IAppDbContext db, IAsyncQueryExecutor query, Guid conversationId, CancellationToken ct) =>
        query.CountAsync(db.ChatMessages.Where(m => m.ConversationId == conversationId), ct);
}
