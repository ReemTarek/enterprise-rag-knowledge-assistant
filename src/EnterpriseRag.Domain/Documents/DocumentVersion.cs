using EnterpriseRag.Domain.Common;

namespace EnterpriseRag.Domain.Documents;

public class DocumentVersion : AuditableEntity
{
    public const int MaxFileNameLength = 255;
    public const int MaxStorageKeyLength = 512;
    public const int MaxErrorCodeLength = 64;

    private DocumentVersion()
    {
    }

    public Guid DocumentId { get; private set; }

    /// <summary>Copy of the owning document's knowledge base (denormalised for the per-KB duplicate-hash unique index).</summary>
    public Guid KnowledgeBaseId { get; private set; }

    public int VersionNumber { get; private set; }

    public string OriginalFileName { get; private set; } = string.Empty;

    public DetectedFileType FileType { get; private set; }

    public string ContentType { get; private set; } = string.Empty;

    public string StorageKey { get; private set; } = string.Empty;

    public string? Sha256 { get; private set; }

    public long? SizeBytes { get; private set; }

    public DocumentVersionStatus Status { get; private set; }

    public string? ErrorCode { get; private set; }

    /// <summary>The index configuration (embedding model and dimensions) this version was indexed under; null until Indexed.</summary>
    public Guid? IndexConfigurationId { get; private set; }

    public int? ChunkCount { get; private set; }

    /// <summary>When the current (or last) processing run started or last proved it was alive; the stale sweep compares it with the claim timeout.</summary>
    public DateTime? ProcessingStartedAt { get; private set; }

    /// <summary>Number of processing runs started. Incremented and saved when a run is claimed, BEFORE any parsing, so a document that crashes the Worker is bounded by MaxAttempts.</summary>
    public int ProcessingAttempts { get; private set; }

    /// <summary>For a transiently failed version: the earliest time the next run may be claimed. Null means no automatic retry.</summary>
    public DateTime? NextAttemptAt { get; private set; }

    /// <summary>Non-fatal quality note of an indexed version (for example <c>arabic_pdf_low_quality</c>); null when there is none.</summary>
    public string? WarningCode { get; private set; }

    public byte[] RowVersion { get; set; } = [];

    public static bool CanTransitionTo(DocumentVersionStatus from, DocumentVersionStatus to) => (from, to) switch
    {
        (DocumentVersionStatus.Pending, DocumentVersionStatus.Uploading) => true,
        (DocumentVersionStatus.Uploading, DocumentVersionStatus.Uploaded) => true,
        (DocumentVersionStatus.Uploading, DocumentVersionStatus.Failed) => true,
        (DocumentVersionStatus.Uploaded, DocumentVersionStatus.Processing) => true,
        (DocumentVersionStatus.Processing, DocumentVersionStatus.Indexed) => true,
        (DocumentVersionStatus.Processing, DocumentVersionStatus.Failed) => true,
        (DocumentVersionStatus.Failed, DocumentVersionStatus.Processing) => true,
        (DocumentVersionStatus.Indexed, DocumentVersionStatus.Deleting) => true,
        (DocumentVersionStatus.Uploaded, DocumentVersionStatus.Deleting) => true,
        (DocumentVersionStatus.Failed, DocumentVersionStatus.Deleting) => true,
        (DocumentVersionStatus.Processing, DocumentVersionStatus.Deleting) => true,
        (DocumentVersionStatus.Deleting, DocumentVersionStatus.Deleted) => true,
        _ => false,
    };

    public static string ContentTypeFor(DetectedFileType type) => type switch
    {
        DetectedFileType.Pdf => "application/pdf",
        DetectedFileType.Docx => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
        DetectedFileType.Txt => "text/plain; charset=utf-8",
        _ => throw new DomainException("Unsupported file type."),
    };

    internal static DocumentVersion Create(
        Guid documentId, Guid knowledgeBaseId, int versionNumber, string originalFileName, DetectedFileType type, string storageKey)
    {
        if (string.IsNullOrWhiteSpace(originalFileName)
            || originalFileName.Length > MaxFileNameLength
            || originalFileName.Any(char.IsControl))
        {
            throw new DomainException($"File name must be 1-{MaxFileNameLength} characters without control characters.");
        }

        if (string.IsNullOrWhiteSpace(storageKey) || storageKey.Length > MaxStorageKeyLength)
        {
            throw new DomainException($"Storage key must be 1-{MaxStorageKeyLength} characters.");
        }

        return new DocumentVersion
        {
            DocumentId = documentId,
            KnowledgeBaseId = knowledgeBaseId,
            VersionNumber = versionNumber,
            OriginalFileName = originalFileName,
            FileType = type,
            ContentType = ContentTypeFor(type),
            StorageKey = storageKey,
            Status = DocumentVersionStatus.Pending,
        };
    }

    internal void TransitionTo(DocumentVersionStatus to)
    {
        if (!CanTransitionTo(Status, to))
        {
            throw new DomainException($"Illegal document version transition from {Status} to {to}.");
        }

        Status = to;
    }

    internal void CompleteUpload(string sha256, long sizeBytes)
    {
        TransitionTo(DocumentVersionStatus.Uploaded);
        Sha256 = sha256;
        SizeBytes = sizeBytes;
        ErrorCode = null;
    }

    internal void Fail(string errorCode)
    {
        TransitionTo(DocumentVersionStatus.Failed);
        ErrorCode = errorCode;
    }

    internal void BeginProcessing(DateTime utcNow)
    {
        if (Status is DocumentVersionStatus.Failed && Sha256 is null)
        {
            throw new DomainException("A version whose upload failed has no content to process.");
        }

        TransitionTo(DocumentVersionStatus.Processing);
        ProcessingAttempts++;
        ProcessingStartedAt = utcNow;
        ErrorCode = null;
        NextAttemptAt = null;
        WarningCode = null;
    }

    internal void Touch(DateTime utcNow)
    {
        if (Status != DocumentVersionStatus.Processing)
        {
            throw new DomainException("Only a version that is being processed can be touched.");
        }

        ProcessingStartedAt = utcNow;
    }

    internal void CompleteIndexing(Guid indexConfigurationId, int chunkCount, string? warningCode)
    {
        if (indexConfigurationId == Guid.Empty || chunkCount < 1)
        {
            throw new DomainException("An indexed version needs an index configuration and at least one chunk.");
        }

        TransitionTo(DocumentVersionStatus.Indexed);
        IndexConfigurationId = indexConfigurationId;
        ChunkCount = chunkCount;
        ErrorCode = null;
        NextAttemptAt = null;
        WarningCode = warningCode;
    }

    internal void RejectDuplicate(string errorCode)
    {
        if (Status is not (DocumentVersionStatus.Uploaded or DocumentVersionStatus.Failed) || Sha256 is null)
        {
            throw new DomainException("Only an uploaded or failed version with content can be rejected as a duplicate.");
        }

        Status = DocumentVersionStatus.Failed;
        ErrorCode = errorCode;
        NextAttemptAt = null;
    }

    internal void FailIndexed(string errorCode)
    {
        if (Status != DocumentVersionStatus.Indexed)
        {
            throw new DomainException("Only an indexed version can be failed after the fact.");
        }

        Status = DocumentVersionStatus.Failed;
        ErrorCode = errorCode;
        NextAttemptAt = null;
        WarningCode = null;
    }

    internal void MoveToIndexConfiguration(Guid indexConfigurationId)
    {
        if (Status != DocumentVersionStatus.Indexed || indexConfigurationId == Guid.Empty)
        {
            throw new DomainException("Only an indexed version can move to another index configuration.");
        }

        IndexConfigurationId = indexConfigurationId;
    }

    internal void FailProcessing(string errorCode, DateTime? nextAttemptAt)
    {
        TransitionTo(DocumentVersionStatus.Failed);
        ErrorCode = errorCode;
        NextAttemptAt = nextAttemptAt;
    }
}
