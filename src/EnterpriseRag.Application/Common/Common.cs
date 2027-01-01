namespace EnterpriseRag.Application.Common;

/// <summary>The request conflicts with current state (duplicate, last owner, ...). Maps to HTTP 409.</summary>
public class ConflictException(string message) : Exception(message);

/// <summary>
/// An optimistic-concurrency check on a knowledge base failed: the row version the client supplied (If-Match) is
/// stale, or someone else changed it in the meantime. Maps to HTTP 412. Subclass of <see cref="ConflictException"/> so
/// code that handles conflicts generically keeps working.
/// </summary>
public sealed class ConcurrencyConflictException(string message) : ConflictException(message);

/// <summary>
/// The same content (SHA-256) is already active in the knowledge base. Maps to HTTP 409 with
/// <see cref="ExistingDocumentId"/> so the client can link to the existing document.
/// </summary>
public sealed class DuplicateDocumentException(Guid existingDocumentId)
    : ConflictException("A document with the same content already exists in this knowledge base.")
{
    public Guid ExistingDocumentId { get; } = existingDocumentId;
}

/// <summary>
/// An uploaded file was rejected. <see cref="Code"/> is one of <see cref="FileRejectionCodes"/> and is safe to return to
/// the client (it never contains file names or content). The API maps <c>too_large</c> to HTTP 413 and the other codes
/// to 400 (<c>file-rejected</c> problem type carrying the code).
/// </summary>
public sealed class FileRejectedException(string code) : Exception("The file was rejected: " + code + ".")
{
    public string Code { get; } = code;
}

/// <summary>Stable rejection codes (also stored as the failed version's <c>ErrorCode</c>).</summary>
public static class FileRejectionCodes
{
    public const string Empty = "empty";
    public const string TooLarge = "too_large";
    public const string UnsupportedType = "unsupported_type";
    public const string ContentMismatch = "content_mismatch";
    public const string Corrupt = "corrupt";
    public const string Malware = "malware";
}

public sealed record PagedResult<T>(IReadOnlyList<T> Items, int Page, int PageSize, int TotalCount);

public static class Paging
{
    public const int DefaultPageSize = 20;
    public const int MaxPageSize = 100;

    /// <summary>The largest page whose skip still fits in an <see cref="int"/> at <see cref="MaxPageSize"/>.</summary>
    public const int MaxPage = int.MaxValue / MaxPageSize;

    /// <summary>
    /// Normalizes paging input: page between 1 and <see cref="MaxPage"/> (larger pages are clamped, so they return an
    /// empty page instead of overflowing); page size defaults to 20 when &lt; 1 and is capped at 100.
    /// </summary>
    public static (int Page, int PageSize, int Skip) Normalize(int page, int pageSize)
    {
        var p = Math.Clamp(page, 1, MaxPage);
        var size = pageSize < 1 ? DefaultPageSize : Math.Min(pageSize, MaxPageSize);
        var skip = ((long)p - 1) * size; // <= (MaxPage - 1) * MaxPageSize < int.MaxValue
        return (p, size, (int)skip);
    }
}

/// <summary>Audit action names. Entries never carry passwords, tokens or hashes.</summary>
public static class AuditActions
{
    public const string LoginSucceeded = "auth.login.succeeded";
    public const string LoginFailed = "auth.login.failed";
    public const string TokenRefreshed = "auth.token.refreshed";
    public const string RefreshTokenReuseDetected = "auth.token.reuse_detected";
    public const string Logout = "auth.logout";
    public const string PasswordChanged = "user.password.changed";
    public const string UserCreated = "user.created";
    public const string UserDeactivated = "user.deactivated";
    public const string PasswordReset = "user.password.reset";
    public const string KnowledgeBaseCreated = "kb.created";
    public const string KnowledgeBaseUpdated = "kb.updated";
    public const string KnowledgeBaseDeleted = "kb.deleted";
    public const string MemberAdded = "kb.member.added";
    public const string MemberRoleChanged = "kb.member.role_changed";
    public const string MemberRemoved = "kb.member.removed";
    public const string DocumentUploaded = "document.uploaded";
    public const string DocumentUploadFailed = "document.upload_failed";
    public const string DocumentDownloaded = "document.downloaded";
    public const string DocumentObjectMissing = "document.object_missing";
    public const string DocumentRenamed = "document.renamed";
    public const string DocumentDeleted = "document.deleted";
    public const string DocumentPurged = "document.purged";
    public const string DocumentIndexed = "document.indexed";
    public const string DocumentIndexFailed = "document.index_failed";
    public const string QuestionAsked = "rag.question.asked";
    public const string AnswerProduced = "rag.answer.produced";
    public const string ConversationCreated = "conversation.created";
    public const string ConversationRenamed = "conversation.renamed";
    public const string ConversationDeleted = "conversation.deleted";
    public const string ConversationPurged = "conversation.purged";
}

public static class AuditTargets
{
    public const string User = "User";
    public const string KnowledgeBase = "KnowledgeBase";
    public const string Document = "Document";
    public const string Conversation = "Conversation";
}
