using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Security;
using EnterpriseRag.Domain.KnowledgeBases;

namespace EnterpriseRag.Application.Conversations;

/// <summary>The caller's own conversations in a knowledge base, most recently active first. Other members' conversations are never listed.</summary>
public sealed class ListConversationsHandler(IAppDbContext db, IAsyncQueryExecutor query, IAccessPolicy policy, ICurrentUserService currentUser)
{
    public async Task<PagedResult<ConversationDto>> HandleAsync(ListConversationsQuery request, CancellationToken ct)
    {
        var userId = currentUser.RequireUserId();
        await policy.RequireKnowledgeBaseAsync(request.KnowledgeBaseId, KnowledgeBaseRole.Viewer, ct);
        var (page, pageSize, skip) = Paging.Normalize(request.Page, request.PageSize);

        var mine = db.Conversations.Where(c => c.KnowledgeBaseId == request.KnowledgeBaseId && c.OwnerUserId == userId);
        var total = await query.CountAsync(mine, ct);
        var rows = await query.ToListAsync(
            mine.OrderByDescending(c => c.UpdatedAt).ThenByDescending(c => c.Id)
                .Skip(skip).Take(pageSize)
                .Select(c => new { Conversation = c, Count = db.ChatMessages.Count(m => m.ConversationId == c.Id) }),
            ct);

        return new PagedResult<ConversationDto>(rows.Select(r => ConversationDto.From(r.Conversation, r.Count)).ToList(), page, pageSize, total);
    }
}
