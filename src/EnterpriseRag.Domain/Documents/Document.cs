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

    /// <summary>
    /// The version queries may read: the newest indexed one. Moves forward only (a lower version number never replaces it),
    /// whereas <see cref="CurrentVersionId"/> keeps meaning "newest uploaded". Like <see cref="CurrentVersionId"/> it has no
    /// foreign key (cycle with the versions); the domain guarantees it points at one of this document's versions.
    /// </summary>
    public Guid? IndexedVersionId { get; private set; }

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

    /// <summary>Uploaded or Failed (with content) to Processing: counts the attempt and records the start. Callers save immediately, before parsing.</summary>
    public void StartProcessing(Guid versionId, DateTime utcNow)
    {
        EnsureUtc(utcNow);
        Find(versionId).BeginProcessing(utcNow);
    }

    /// <summary>Proof of life of a long run: moves the processing start so the stale sweep does not mistake a slow job for a dead one.</summary>
    public void TouchProcessing(Guid versionId, DateTime utcNow)
    {
        EnsureUtc(utcNow);
        Find(versionId).Touch(utcNow);
    }

    /// <summary>
    /// Processing to Indexed. The queryable pointer moves only to a higher version number; the method returns the version it
    /// replaced (so the caller can retire its vectors), or null when there was none or the pointer did not move (an older
    /// version finishing late must never retire a newer one).
    /// </summary>
    public Guid? MarkVersionIndexed(Guid versionId, Guid indexConfigurationId, int chunkCount, string? warningCode = null)
    {
        if (warningCode is not null && !ErrorCodeRegex().IsMatch(warningCode))
        {
            throw new DomainException("Warning code must be 1-64 characters of [a-z0-9_].");
        }

        var version = Find(versionId);
        version.CompleteIndexing(indexConfigurationId, chunkCount, warningCode);

        var indexed = IndexedVersionId is { } id ? _versions.FirstOrDefault(v => v.Id == id) : null;
        if (indexed is not null && version.VersionNumber <= indexed.VersionNumber)
        {
            return null;
        }

        var previous = IndexedVersionId;
        IndexedVersionId = version.Id;
        return previous;
    }

    /// <summary>
    /// Uploaded or Failed to Failed with a terminal reason: the content is already active in this knowledge base (another version
    /// holds the unique hash), so this version can never be indexed and must not be claimed again. The attempt counter is untouched.
    /// </summary>
    public void RejectDuplicateContent(Guid versionId, string reasonCode)
    {
        if (reasonCode is null || !ErrorCodeRegex().IsMatch(reasonCode))
        {
            throw new DomainException("Error code must be 1-64 characters of [a-z0-9_].");
        }

        Find(versionId).RejectDuplicate(reasonCode);
    }

    /// <summary>
    /// An Indexed version was re-embedded under another index configuration (a model-change rebuild): points it at the new one.
    /// Status, pointer and chunk count are unchanged.
    /// </summary>
    public void MarkVersionReindexed(Guid versionId, Guid indexConfigurationId) =>
        Find(versionId).MoveToIndexConfiguration(indexConfigurationId);

    /// <summary>
    /// Indexed to Failed with a terminal reason: a model-change rebuild could not re-embed this version (its file is gone,
    /// unreadable or has no text any more), so it must not stay answerable from an index that does not contain it and must not be
    /// claimed again. The document's indexed pointer is left as it is: it no longer names an Indexed version, which retrieval
    /// treats as "nothing to answer from".
    /// </summary>
    public void FailIndexedVersion(Guid versionId, string reasonCode)
    {
        if (reasonCode is null || !ErrorCodeRegex().IsMatch(reasonCode))
        {
            throw new DomainException("Error code must be 1-64 characters of [a-z0-9_].");
        }

        Find(versionId).FailIndexed(reasonCode);
    }

    /// <summary>Processing to Failed with a stable reason code; <paramref name="nextAttemptAt"/> null means no automatic retry.</summary>
    public void FailProcessing(Guid versionId, string reasonCode, DateTime? nextAttemptAt)
    {
        if (reasonCode is null || !ErrorCodeRegex().IsMatch(reasonCode))
        {
            throw new DomainException("Error code must be 1-64 characters of [a-z0-9_].");
        }

        if (nextAttemptAt is { Kind: not DateTimeKind.Utc })
        {
            throw new DomainException("Timestamp must be in UTC.");
        }

        Find(versionId).FailProcessing(reasonCode, nextAttemptAt);
    }

    private static void EnsureUtc(DateTime utcNow)
    {
        if (utcNow.Kind != DateTimeKind.Utc)
        {
            throw new DomainException("Timestamp must be in UTC.");
        }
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
