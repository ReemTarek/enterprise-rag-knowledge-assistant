using EnterpriseRag.Domain.Conversations;

namespace EnterpriseRag.Application.Conversations;

// Every record that carries a title, question or message text overrides ToString: the generated printer would put that text into any
// log line that formats the object (MVC logs at Trace, exception filters, debugger displays). Ids and counts only.

/// <summary>A conversation of the caller. <see cref="Title"/> is user content (empty until the first question).</summary>
public sealed record ConversationDto(Guid Id, Guid KnowledgeBaseId, string Title, DateTime CreatedAt, DateTime UpdatedAt, int MessageCount)
{
    public override string ToString() => $"{nameof(ConversationDto)} {{ Id = {Id}, MessageCount = {MessageCount} }}";

    internal static ConversationDto From(Conversation conversation, int messageCount) =>
        new(conversation.Id, conversation.KnowledgeBaseId, conversation.Title, conversation.CreatedAt, conversation.UpdatedAt, messageCount);
}

/// <summary>
/// A saved message. Content is empty for Cancelled and Failed messages. <see cref="Role"/> is <c>User</c> or <c>Assistant</c>,
/// <see cref="Status"/> is <c>Complete</c>, <c>Cancelled</c> or <c>Failed</c>, <see cref="FailureCode"/> a stable code or null.
/// </summary>
public sealed record ChatMessageDto(
    Guid Id,
    string Role,
    string Content,
    string Language,
    string Status,
    bool InsufficientInformation,
    string? FailureCode,
    DateTime CreatedAt,
    IReadOnlyList<MessageSourceDto> Sources)
{
    public override string ToString() => $"{nameof(ChatMessageDto)} {{ Id = {Id}, Role = {Role}, Status = {Status}, Sources = {Sources.Count} }}";

    internal static ChatMessageDto From(ChatMessage message, IReadOnlyList<MessageSourceDto> sources)
    {
        // A message that did not complete shows no text and no citations, whatever the row holds.
        var complete = message.Status == ChatMessageStatus.Complete;
        return new ChatMessageDto(
            message.Id,
            message.Role.ToString(),
            complete ? message.Content : string.Empty,
            message.Language,
            message.Status.ToString(),
            complete && message.InsufficientInformation,
            message.Status == ChatMessageStatus.Failed ? message.FailureCode : null,
            message.CreatedAt,
            complete ? sources : []);
    }
}

/// <summary>
/// A citation as history shows it, rebuilt from SQL at read time. When <see cref="Available"/> is false (the document is deleted, is
/// not in this knowledge base, or the version can no longer be opened) title, heading, version number and pages are all null: nothing
/// of the document is revealed, only the ids the caller already had.
/// </summary>
public sealed record MessageSourceDto(
    int Marker,
    Guid DocumentId,
    bool Available,
    string? Title,
    Guid VersionId,
    int? VersionNumber,
    int? PageStart,
    int? PageEnd,
    string? Heading,
    bool OlderVersion)
{
    public override string ToString() => $"{nameof(MessageSourceDto)} {{ Marker = {Marker}, Available = {Available} }}";
}

public sealed record CreateConversationCommand(Guid KnowledgeBaseId);

public sealed record ListConversationsQuery(Guid KnowledgeBaseId, int Page, int PageSize);

public sealed record GetConversationQuery(Guid KnowledgeBaseId, Guid ConversationId);

/// <summary><see cref="Title"/> is user content: redacted in <c>ToString</c>.</summary>
public sealed record RenameConversationCommand(Guid KnowledgeBaseId, Guid ConversationId, string Title)
{
    public override string ToString() => $"{nameof(RenameConversationCommand)} {{ KnowledgeBaseId = {KnowledgeBaseId}, ConversationId = {ConversationId} }}";
}

public sealed record DeleteConversationCommand(Guid KnowledgeBaseId, Guid ConversationId);

public sealed record ListMessagesQuery(Guid KnowledgeBaseId, Guid ConversationId, int Page, int PageSize);
