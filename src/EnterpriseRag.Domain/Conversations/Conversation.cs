using EnterpriseRag.Domain.Common;

namespace EnterpriseRag.Domain.Conversations;

/// <summary>
/// A saved exchange between one member and one knowledge base: a display log, never model input. Readable only by
/// <see cref="OwnerUserId"/> (not by other members, the knowledge base Owner or administrators). Hard-deleted, never soft-deleted.
/// The title is user content derived from the first question: it never reaches a log or an audit entry.
/// </summary>
public sealed class Conversation : Entity
{
    public const int MaxTitleLength = 120;
    public const int DerivedTitleLength = 60;

    private Conversation()
    {
    }

    public Guid KnowledgeBaseId { get; private set; }

    public Guid OwnerUserId { get; private set; }

    /// <summary>Empty until the first question (or a rename) sets it.</summary>
    public string Title { get; private set; } = string.Empty;

    public DateTime CreatedAt { get; private set; }

    public DateTime UpdatedAt { get; private set; }

    public static Conversation Create(Guid knowledgeBaseId, Guid ownerUserId, DateTime now)
    {
        EnsureUtc(now);
        return new Conversation { KnowledgeBaseId = knowledgeBaseId, OwnerUserId = ownerUserId, CreatedAt = now, UpdatedAt = now };
    }

    /// <summary>Trims, then 1 to <see cref="MaxTitleLength"/> characters or <see cref="DomainException"/>.</summary>
    public void Rename(string title, DateTime now)
    {
        EnsureUtc(now);
        var trimmed = title?.Trim() ?? string.Empty;
        if (trimmed.Length is < 1 or > MaxTitleLength)
        {
            throw new DomainException($"A conversation title must be between 1 and {MaxTitleLength} characters.");
        }

        Title = trimmed;
        UpdatedAt = now;
    }

    /// <summary>Gives a still untitled conversation the title derived from its first question; later calls change nothing.</summary>
    public void SetTitleFromFirstQuestion(string question, DateTime now)
    {
        EnsureUtc(now);
        if (Title.Length == 0)
        {
            Title = ConversationTitle.Derive(question);
        }
    }

    /// <summary>Records activity (a new message); the list is ordered by it. Never moves backwards.</summary>
    public void Touch(DateTime now)
    {
        EnsureUtc(now);
        if (now > UpdatedAt)
        {
            UpdatedAt = now;
        }
    }

    private static void EnsureUtc(DateTime value)
    {
        if (value.Kind != DateTimeKind.Utc)
        {
            throw new DomainException("Timestamp must be in UTC.");
        }
    }
}
