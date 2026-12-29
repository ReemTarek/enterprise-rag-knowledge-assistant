namespace EnterpriseRag.Application.Answers;

/// <summary>
/// One source of an answer. Title and version number come from SQL, never from the vector payload. <c>ToString</c> is redacted:
/// the generated record printer would put the document title into any log line that formats the object (for example MVC at Trace).
/// </summary>
public sealed record CitationDto(
    int Marker, Guid DocumentId, string DocumentTitle, Guid VersionId, int VersionNumber,
    int? PageStart, int? PageEnd, string? Heading, Guid ChunkId, float Score)
{
    public override string ToString() => $"{nameof(CitationDto)} {{ Marker = {Marker} }}";
}

/// <summary>
/// <see cref="Language"/> is the detected question language (<c>ar</c>, <c>de</c> or <c>en</c>). <c>ToString</c> is redacted (the answer
/// text is document-derived).
/// </summary>
public sealed record AnswerDto(string Answer, string Language, bool InsufficientInformation, IReadOnlyList<CitationDto> Citations)
{
    public override string ToString() => $"{nameof(AnswerDto)} {{ Citations = {Citations.Count} }}";
}

/// <summary><c>ToString</c> is redacted: the question is user text and must not appear in any log line that formats the command.</summary>
public sealed record AnswerQuestionCommand(Guid KnowledgeBaseId, string Question)
{
    public override string ToString() => $"{nameof(AnswerQuestionCommand)} {{ KnowledgeBaseId = {KnowledgeBaseId} }}";
}
