using System.Text.RegularExpressions;
using EnterpriseRag.Domain.Common;

namespace EnterpriseRag.Domain.Indexing;

/// <summary>
/// Metadata of one indexed chunk (which version, which index configuration, where it came from). The text itself lives only in
/// the vector store payload (and in the stored file); SQL keeps a hash so a rebuild or an audit can verify it, never the text.
/// </summary>
public sealed partial class DocumentChunk : Entity
{
    public const int MaxHeadingLength = 300;

    private DocumentChunk()
    {
    }

    public Guid KnowledgeBaseId { get; private set; }

    public Guid DocumentId { get; private set; }

    public Guid VersionId { get; private set; }

    public Guid IndexConfigurationId { get; private set; }

    public int ChunkIndex { get; private set; }

    public int TokenCount { get; private set; }

    public int? PageStart { get; private set; }

    public int? PageEnd { get; private set; }

    public string? Heading { get; private set; }

    /// <summary>Lowercase hex SHA-256 of the chunk text.</summary>
    public string TextSha256 { get; private set; } = string.Empty;

    public static DocumentChunk Create(
        Guid knowledgeBaseId,
        Guid documentId,
        Guid versionId,
        Guid indexConfigurationId,
        int chunkIndex,
        int tokenCount,
        int? pageStart,
        int? pageEnd,
        string? heading,
        string textSha256)
    {
        if (chunkIndex < 0 || tokenCount < 1)
        {
            throw new DomainException("Chunk index must not be negative and the token count must be positive.");
        }

        if ((pageStart is not null && pageStart < 1) || (pageEnd is not null && (pageEnd < 1 || (pageStart is not null && pageEnd < pageStart))))
        {
            throw new DomainException("Page numbers must be positive and the range must not be reversed.");
        }

        if (heading is { Length: > MaxHeadingLength })
        {
            throw new DomainException($"Heading must be at most {MaxHeadingLength} characters.");
        }

        if (!HexSha256().IsMatch(textSha256 ?? string.Empty))
        {
            throw new DomainException("The text hash must be 64 lowercase hex characters.");
        }

        return new DocumentChunk
        {
            KnowledgeBaseId = knowledgeBaseId,
            DocumentId = documentId,
            VersionId = versionId,
            IndexConfigurationId = indexConfigurationId,
            ChunkIndex = chunkIndex,
            TokenCount = tokenCount,
            PageStart = pageStart,
            PageEnd = pageEnd,
            Heading = heading,
            TextSha256 = textSha256!,
        };
    }

    [GeneratedRegex("^[0-9a-f]{64}$", RegexOptions.CultureInvariant)]
    private static partial Regex HexSha256();
}
