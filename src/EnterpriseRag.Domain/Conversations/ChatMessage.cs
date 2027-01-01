using System.Text.RegularExpressions;
using EnterpriseRag.Domain.Common;

namespace EnterpriseRag.Domain.Conversations;

/// <summary>
/// One message of a conversation. A <see cref="ChatMessageStatus.Cancelled"/> or <see cref="ChatMessageStatus.Failed"/> assistant message
/// stores no text and no sources: what the model had produced by then was never validated (uncited, possibly invented markers), so it is
/// never saved. <see cref="Content"/> is user or model text and must not be logged; the type has no <c>ToString</c> that prints it.
/// </summary>
public sealed partial class ChatMessage : Entity
{
    public const int MaxPromptVersionLength = 32;
    public const int MaxFailureCodeLength = 64;

    private readonly List<MessageSource> _sources = [];

    private ChatMessage()
    {
    }

    public Guid ConversationId { get; private set; }

    public ChatRole Role { get; private set; }

    /// <summary>The question, the validated answer or the fixed insufficient-information text; empty for Cancelled and Failed.</summary>
    public string Content { get; private set; } = string.Empty;

    /// <summary><c>ar</c>, <c>de</c> or <c>en</c>.</summary>
    public string Language { get; private set; } = "en";

    public ChatMessageStatus Status { get; private set; }

    public bool InsufficientInformation { get; private set; }

    /// <summary>The prompt version that produced an assistant message; null for a question.</summary>
    public string? PromptVersion { get; private set; }

    /// <summary>A stable lower-case code (never a message) for a Failed message; otherwise null.</summary>
    public string? FailureCode { get; private set; }

    public DateTime CreatedAt { get; private set; }

    public IReadOnlyCollection<MessageSource> Sources => _sources;

    public static ChatMessage CreateUser(Guid conversationId, string question, string language, DateTime now)
    {
        if (string.IsNullOrWhiteSpace(question))
        {
            throw new DomainException("A question must not be blank.");
        }

        return New(conversationId, ChatRole.User, question, language, ChatMessageStatus.Complete, false, null, null, now);
    }

    public static ChatMessage CreateAssistantComplete(
        Guid conversationId,
        string content,
        string language,
        bool insufficientInformation,
        string promptVersion,
        IEnumerable<MessageSource> sources,
        DateTime now)
    {
        ArgumentNullException.ThrowIfNull(sources);
        if (string.IsNullOrWhiteSpace(content))
        {
            throw new DomainException("A completed answer must have text.");
        }

        var list = sources.ToList();
        if (insufficientInformation && list.Count > 0)
        {
            throw new DomainException("An insufficient-information answer cites no sources.");
        }

        if (list.Select(s => s.Marker).Distinct().Count() != list.Count)
        {
            throw new DomainException("A marker can be stored once per message.");
        }

        var message = New(conversationId, ChatRole.Assistant, content, language, ChatMessageStatus.Complete, insufficientInformation, promptVersion, null, now);
        foreach (var source in list)
        {
            source.MessageId = message.Id;
            message._sources.Add(source);
        }

        return message;
    }

    public static ChatMessage CreateAssistantCancelled(Guid conversationId, string language, string promptVersion, DateTime now) =>
        New(conversationId, ChatRole.Assistant, string.Empty, language, ChatMessageStatus.Cancelled, false, promptVersion, null, now);

    public static ChatMessage CreateAssistantFailed(Guid conversationId, string language, string promptVersion, string failureCode, DateTime now)
    {
        if (failureCode is null || !CodeRegex().IsMatch(failureCode))
        {
            throw new DomainException($"A failure code must be 1-{MaxFailureCodeLength} characters of [a-z0-9_].");
        }

        return New(conversationId, ChatRole.Assistant, string.Empty, language, ChatMessageStatus.Failed, false, promptVersion, failureCode, now);
    }

    private static ChatMessage New(
        Guid conversationId,
        ChatRole role,
        string content,
        string language,
        ChatMessageStatus status,
        bool insufficient,
        string? promptVersion,
        string? failureCode,
        DateTime now)
    {
        if (now.Kind != DateTimeKind.Utc)
        {
            throw new DomainException("Timestamp must be in UTC.");
        }

        if (language is not ("ar" or "de" or "en"))
        {
            throw new DomainException("The language must be ar, de or en.");
        }

        if (role == ChatRole.Assistant && (string.IsNullOrWhiteSpace(promptVersion) || promptVersion.Length > MaxPromptVersionLength))
        {
            throw new DomainException($"An answer records its prompt version (at most {MaxPromptVersionLength} characters).");
        }

        return new ChatMessage
        {
            ConversationId = conversationId,
            Role = role,
            Content = content,
            Language = language,
            Status = status,
            InsufficientInformation = insufficient,
            PromptVersion = promptVersion,
            FailureCode = failureCode,
            CreatedAt = now,
        };
    }

    [GeneratedRegex("^[a-z0-9_]{1,64}$", RegexOptions.CultureInvariant)]
    private static partial Regex CodeRegex();
}
