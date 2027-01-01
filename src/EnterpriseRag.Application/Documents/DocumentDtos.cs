using EnterpriseRag.Domain.Documents;

namespace EnterpriseRag.Application.Documents;

/// <summary>
/// A document as seen by a member. <see cref="Status"/> is the status of the current version, or of the latest version
/// when none is current (e.g. every upload failed). <see cref="RowVersion"/> is base64 and is echoed back for renames
/// (If-Match). <see cref="Versions"/> (newest first) is filled by the details query only; list items carry null.
/// </summary>
public sealed record DocumentDto(
    Guid Id,
    Guid KnowledgeBaseId,
    string Title,
    Guid? CurrentVersionId,
    DocumentVersionStatus Status,
    string? ErrorCode,
    string? WarningCode,
    VersionDto? CurrentVersion,
    int VersionCount,
    DateTime CreatedAt,
    DateTime? UpdatedAt,
    string RowVersion,
    IReadOnlyList<VersionDto>? Versions = null)
{
    internal static DocumentDto From(Document document, bool includeVersions = false)
    {
        var current = document.CurrentVersionId is { } id ? document.Versions.FirstOrDefault(v => v.Id == id) : null;
        var latest = document.Versions.MaxBy(v => v.VersionNumber);
        var described = current ?? latest;
        var status = described?.Status ?? DocumentVersionStatus.Pending;
        return new DocumentDto(
            document.Id,
            document.KnowledgeBaseId,
            document.Title,
            current?.Id,
            status,
            described?.ErrorCode,
            described?.WarningCode,
            current is null ? null : VersionDto.From(current),
            document.Versions.Count,
            document.CreatedAt,
            document.UpdatedAt,
            Convert.ToBase64String(document.RowVersion),
            includeVersions
                ? document.Versions.OrderByDescending(v => v.VersionNumber).Select(VersionDto.From).ToList()
                : null);
    }
}

/// <summary>One immutable file version. Storage keys are internal and never exposed.</summary>
public sealed record VersionDto(
    Guid Id,
    int VersionNumber,
    string OriginalFileName,
    string ContentType,
    long? SizeBytes,
    string? Sha256,
    DocumentVersionStatus Status,
    string? ErrorCode,
    string? WarningCode,
    DateTime CreatedAt)
{
    internal static VersionDto From(DocumentVersion v) =>
        new(v.Id, v.VersionNumber, v.OriginalFileName, v.ContentType, v.SizeBytes, v.Sha256, v.Status, v.ErrorCode, v.WarningCode, v.CreatedAt);
}

/// <summary>A downloadable file: the caller streams <see cref="Content"/> to the client and disposes it.</summary>
public sealed record DownloadResult(Stream Content, string FileName, string ContentType, long? Size);

/// <summary>Counts of one purge run (no names or keys are ever reported).</summary>
public sealed record PurgeResult(int DocumentsPurged, int ObjectsDeleted, int Failures, int ConversationsPurged = 0)
{
    /// <summary>
    /// The three counts that existed before <see cref="ConversationsPurged"/> was added, so <c>var (documents, objects, failures) = result</c>
    /// keeps compiling and keeps meaning the same thing (the synthesized deconstruction has four parts).
    /// </summary>
    public void Deconstruct(out int documentsPurged, out int objectsDeleted, out int failures) =>
        (documentsPurged, objectsDeleted, failures) = (DocumentsPurged, ObjectsDeleted, Failures);
}

/// <summary>Storage keys are generated from ids only — never from user input (file names, titles).</summary>
public static class StorageKeys
{
    public static string For(Guid knowledgeBaseId, Guid documentId, Guid versionId) =>
        $"kb/{knowledgeBaseId:N}/{documentId:N}/{versionId:N}";
}
