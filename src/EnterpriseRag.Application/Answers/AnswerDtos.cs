namespace EnterpriseRag.Application.Answers;

/// <summary>One source of an answer. Title and version number come from SQL, never from the vector payload.</summary>
public sealed record CitationDto(
    int Marker, Guid DocumentId, string DocumentTitle, Guid VersionId, int VersionNumber,
    int? PageStart, int? PageEnd, string? Heading, Guid ChunkId, float Score);

/// <summary><see cref="Language"/> is the detected question language (<c>ar</c>, <c>de</c> or <c>en</c>).</summary>
public sealed record AnswerDto(string Answer, string Language, bool InsufficientInformation, IReadOnlyList<CitationDto> Citations);

public sealed record AnswerQuestionCommand(Guid KnowledgeBaseId, string Question);
