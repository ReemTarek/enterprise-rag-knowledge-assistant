using EnterpriseRag.Domain.Common;

namespace EnterpriseRag.Domain.Conversations;

/// <summary>
/// One citation that survived validation when the answer was saved: ids, the marker, the page range and the score, nothing else.
/// There is deliberately no title, no heading and no text, and the database has no foreign key to documents or versions: the title
/// is read from the live document when history is shown (so a rename shows at once and a deleted document shows nothing), and a
/// purge of a document is never blocked by, and never silently cascades into, saved conversations.
/// </summary>
public sealed class MessageSource
{
    private MessageSource()
    {
    }

    public Guid MessageId { get; internal set; }

    /// <summary>The <c>[n]</c> of the answer text (1-based).</summary>
    public int Marker { get; private set; }

    public Guid DocumentId { get; private set; }

    public Guid VersionId { get; private set; }

    /// <summary>The chunk of that version (lets history look up the current heading; it may no longer exist).</summary>
    public int ChunkIndex { get; private set; }

    public int? PageStart { get; private set; }

    public int? PageEnd { get; private set; }

    public float Score { get; private set; }

    public static MessageSource Create(int marker, Guid documentId, Guid versionId, int chunkIndex, int? pageStart, int? pageEnd, float score)
    {
        if (marker < 1 || chunkIndex < 0)
        {
            throw new DomainException("A source marker starts at 1 and a chunk index must not be negative.");
        }

        if ((pageStart is not null && pageStart < 1) || (pageEnd is not null && (pageEnd < 1 || (pageStart is not null && pageEnd < pageStart))))
        {
            throw new DomainException("Page numbers must be positive and the range must not be reversed.");
        }

        if (!float.IsFinite(score))
        {
            throw new DomainException("A source score must be a finite number.");
        }

        return new MessageSource
        {
            Marker = marker,
            DocumentId = documentId,
            VersionId = versionId,
            ChunkIndex = chunkIndex,
            PageStart = pageStart,
            PageEnd = pageEnd,
            Score = score,
        };
    }
}
