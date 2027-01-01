namespace EnterpriseRag.Application.Common;

/// <summary>
/// A conflict with a stable machine-readable <see cref="Code"/> (see <c>ConversationCodes</c>): conversation busy, conversation or message
/// limit reached. Maps to HTTP 409 with the code as a problem extension. The message is fixed text; it never carries user content.
/// </summary>
public sealed class CodedConflictException(string code, string message) : ConflictException(message)
{
    public string Code { get; } = code;
}

/// <summary>The caller already has the maximum number of answers streaming at once. Maps to HTTP 429 with code <c>too_many_streams</c>.</summary>
public sealed class TooManyStreamsException() : Exception("Too many answers are streaming for this user at once.");
