namespace EnterpriseRag.API.Contracts;

/// <summary>
/// Body of <c>POST /api/knowledge-bases/{id}/answer</c>. <c>Question</c> is nullable on purpose: a missing property must reach the
/// handler (and be rejected there, AFTER the membership check) instead of being rejected by model binding for any caller.
/// </summary>
public sealed record AnswerRequest(string? Question);
