using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Security;
using FluentValidation;

namespace EnterpriseRag.Application.Conversations;

public sealed class RenameConversationValidator : AbstractValidator<RenameConversationCommand>
{
    public RenameConversationValidator() => ConversationRules.TitleRules(RuleFor(c => c.Title));
}

/// <summary>Renames the caller's conversation (1 to 120 characters after trimming). Access and ownership are checked before the title is looked at.</summary>
public sealed class RenameConversationHandler(
    IAppDbContext db, IAsyncQueryExecutor query, IAccessPolicy policy, ICurrentUserService currentUser, IDateTimeProvider clock, IAuditLogger audit)
{
    private static readonly RenameConversationValidator Validator = new();

    public async Task<ConversationDto> HandleAsync(RenameConversationCommand command, CancellationToken ct)
    {
        var userId = currentUser.RequireUserId();
        var conversation = await ConversationRules.RequireOwnedAsync(db, query, policy, command.KnowledgeBaseId, command.ConversationId, userId, ct);
        await Validator.ValidateAndThrowAsync(command, ct);

        conversation.Rename(command.Title, clock.UtcNow);
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(AuditActions.ConversationRenamed, AuditTargets.Conversation, conversation.Id.ToString(),
            new { knowledgeBaseId = conversation.KnowledgeBaseId }, ct);
        return ConversationDto.From(conversation, await ConversationRules.CountMessagesAsync(db, query, conversation.Id, ct));
    }
}
