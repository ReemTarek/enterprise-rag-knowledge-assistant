using System.Text.RegularExpressions;
using EnterpriseRag.Domain.Common;

namespace EnterpriseRag.Domain.Documents;

public partial class Document : SoftDeletableEntity
{
    public const int MaxTitleLength = 255;
    public const int MaxVersions = 50;

    private readonly List<DocumentVersion> _versions = [];

    private Document()
    {
    }

    public Guid KnowledgeBaseId { get; private set; }

    public string Title { get; private set; } = string.Empty;

    public Guid? CurrentVersionId { get; private set; }

    /// <summary>Next version number to hand out; starts at 1.</summary>
    public int NextVersionNumber { get; private set; } = 1;

    public byte[] RowVersion { get; set; } = [];

    public IReadOnlyCollection<DocumentVersion> Versions => _versions;

    public static Document Create(Guid knowledgeBaseId, string title, Guid createdBy)
    {
        var trimmed = ValidateTitle(title);
        return new Document
        {
            KnowledgeBaseId = knowledgeBaseId,
            Title = trimmed,
            CreatedBy = createdBy.ToString(),
        };
    }

    public void Rename(string title) => Title = ValidateTitle(title);

    /// <summary>
    /// Soft-deletes the document and moves every version that may legally do so (Uploaded, Processing, Indexed, Failed) to
    /// <see cref="DocumentVersionStatus.Deleting"/>, so its content no longer counts as "active" (e.g. for duplicate
    /// detection). Pending/Uploading versions keep their status; the purge removes them with the document.
    /// </summary>
    public void Delete(DateTime utcNow)
    {
        MarkDeleted(utcNow);
        foreach (var version in _versions.Where(v => DocumentVersion.CanTransitionTo(v.Status, DocumentVersionStatus.Deleting)))
        {
            version.TransitionTo(DocumentVersionStatus.Deleting);
        }
    }

    public DocumentVersion AddVersion(string originalFileName, DetectedFileType type, string storageKey, DateTime utcNow)
    {
        if (utcNow.Kind != DateTimeKind.Utc)
        {
            throw new DomainException("Timestamp must be in UTC.");
        }

        if (_versions.Count(v => v.Status != DocumentVersionStatus.Failed) >= MaxVersions)
        {
            throw new DomainException($"A document can have at most {MaxVersions} versions.");
        }

        var version = DocumentVersion.Create(Id, KnowledgeBaseId, NextVersionNumber, originalFileName, type, storageKey);
        version.CreatedAt = utcNow;
        NextVersionNumber++;
        _versions.Add(version);
        return version;
    }

    public void MarkVersionUploading(Guid versionId) =>
        Find(versionId).TransitionTo(DocumentVersionStatus.Uploading);

    public void MarkVersionUploaded(Guid versionId, string sha256, long sizeBytes)
    {
        if (sha256 is null || !Sha256Regex().IsMatch(sha256))
        {
            throw new DomainException("SHA-256 must be 64 hexadecimal characters.");
        }

        if (sizeBytes < 1)
        {
            throw new DomainException("Size must be at least 1 byte.");
        }

        var version = Find(versionId);
        version.CompleteUpload(sha256.ToLowerInvariant(), sizeBytes);

        var current = CurrentVersionId is { } id ? _versions.FirstOrDefault(v => v.Id == id) : null;
        if (current is null || version.VersionNumber > current.VersionNumber)
        {
            CurrentVersionId = version.Id;
        }
    }

    public void MarkVersionFailed(Guid versionId, string errorCode)
    {
        if (errorCode is null || !ErrorCodeRegex().IsMatch(errorCode))
        {
            throw new DomainException("Error code must be 1-64 characters of [a-z0-9_].");
        }

        Find(versionId).Fail(errorCode);
    }

    private static string ValidateTitle(string title)
    {
        var trimmed = title?.Trim() ?? string.Empty;
        if (trimmed.Length is 0 or > MaxTitleLength)
        {
            throw new DomainException($"Title must be between 1 and {MaxTitleLength} characters.");
        }

        return trimmed;
    }

    private DocumentVersion Find(Guid versionId) =>
        _versions.FirstOrDefault(v => v.Id == versionId)
        ?? throw new DomainException("Document version not found.");

    [GeneratedRegex("^[0-9a-fA-F]{64}$")]
    private static partial Regex Sha256Regex();

    [GeneratedRegex("^[a-z0-9_]{1,64}$")]
    private static partial Regex ErrorCodeRegex();
}
