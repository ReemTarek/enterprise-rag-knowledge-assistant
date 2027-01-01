using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Security;

namespace EnterpriseRag.Application.Conversations;

public sealed class GetConversationHandler(IAppDbContext db, IAsyncQueryExecutor query, IAccessPolicy policy, ICurrentUserService currentUser)
{
    public async Task<ConversationDto> HandleAsync(GetConversationQuery request, CancellationToken ct)
    {
        var userId = currentUser.RequireUserId();
        var conversation = await ConversationRules.RequireOwnedAsync(db, query, policy, request.KnowledgeBaseId, request.ConversationId, userId, ct);
        return ConversationDto.From(conversation, await ConversationRules.CountMessagesAsync(db, query, conversation.Id, ct));
    }
}
