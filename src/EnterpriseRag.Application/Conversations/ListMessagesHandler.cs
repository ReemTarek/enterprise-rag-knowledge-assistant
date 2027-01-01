using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Security;
using EnterpriseRag.Domain.Conversations;

namespace EnterpriseRag.Application.Conversations;

/// <summary>
/// The messages of the caller's conversation, oldest first (a question before its answer when they share a timestamp). Membership is checked
/// on every read, and the citations are rebuilt from SQL now (<see cref="MessageSourceResolver"/>): history never trusts what was visible when
/// the answer was written.
/// </summary>
public sealed class ListMessagesHandler(
    IAppDbContext db, IAsyncQueryExecutor query, IAccessPolicy policy, ICurrentUserService currentUser, MessageSourceResolver sources)
{
    public async Task<PagedResult<ChatMessageDto>> HandleAsync(ListMessagesQuery request, CancellationToken ct)
    {
        var userId = currentUser.RequireUserId();
        var conversation = await ConversationRules.RequireOwnedAsync(db, query, policy, request.KnowledgeBaseId, request.ConversationId, userId, ct);
        var (page, pageSize, skip) = Paging.Normalize(request.Page, request.PageSize);

        var all = db.ChatMessages.Where(m => m.ConversationId == conversation.Id);
        var total = await query.CountAsync(all, ct);
        var messages = await query.ToListAsync(
            all.OrderBy(m => m.CreatedAt).ThenBy(m => m.Role == ChatRole.User ? 0 : 1).ThenBy(m => m.Id).Skip(skip).Take(pageSize), ct);

        var resolved = await sources.ResolveAsync(request.KnowledgeBaseId, messages, ct);
        var items = messages
            .Select(m => ChatMessageDto.From(m, resolved.TryGetValue(m.Id, out var list) ? list : []))
            .ToList();
        return new PagedResult<ChatMessageDto>(items, page, pageSize, total);
    }
}
