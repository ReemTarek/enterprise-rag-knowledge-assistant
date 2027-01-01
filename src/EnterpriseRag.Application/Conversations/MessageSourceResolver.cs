using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Documents;
using EnterpriseRag.Domain.Conversations;
using EnterpriseRag.Domain.Indexing;

namespace EnterpriseRag.Application.Conversations;

/// <summary>
/// Rebuilds the citations of saved messages from SQL only (no vector store, no model): a source is <c>Available</c> when its document is
/// live, belongs to this knowledge base and the cited version still exists in a status whose file can be opened; it then carries the
/// document's current title, the version number, the stored pages and, when its chunk row still exists under the active index
/// configuration, the heading. Otherwise nothing about the document is returned (title, heading, version number and pages are null).
/// <c>OlderVersion</c> is true when the cited version is no longer the document's indexed one.
/// </summary>
public sealed class MessageSourceResolver(IAppDbContext db, IAsyncQueryExecutor query)
{
    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<MessageSourceDto>>> ResolveAsync(
        Guid knowledgeBaseId, IReadOnlyList<ChatMessage> messages, CancellationToken ct)
    {
        var stored = messages.SelectMany(m => m.Sources).ToList();
        if (stored.Count == 0)
        {
            return new Dictionary<Guid, IReadOnlyList<MessageSourceDto>>();
        }

        var documentIds = stored.Select(s => s.DocumentId).Distinct().ToList();
        var documents = (await query.ToListAsync(
                db.Documents.Where(d => d.KnowledgeBaseId == knowledgeBaseId && !d.IsDeleted && documentIds.Contains(d.Id)), ct))
            .ToDictionary(d => d.Id);

        var versionIds = stored.Select(s => s.VersionId).Distinct().ToList();
        var activeConfigurationId = await query.FirstOrDefaultAsync(
            db.IndexConfigurations.Where(c => c.Status == IndexConfigurationStatus.Active).Select(c => (Guid?)c.Id), ct);
        var headings = new Dictionary<(Guid VersionId, int ChunkIndex), string?>();
        if (activeConfigurationId is { } configurationId)
        {
            var rows = await query.ToListAsync(
                db.DocumentChunks
                    .Where(c => c.KnowledgeBaseId == knowledgeBaseId && c.IndexConfigurationId == configurationId && versionIds.Contains(c.VersionId))
                    .Select(c => new { c.VersionId, c.ChunkIndex, c.Heading }),
                ct);
            foreach (var row in rows)
            {
                headings[(row.VersionId, row.ChunkIndex)] = row.Heading;
            }
        }

        return messages.Where(m => m.Sources.Count > 0).ToDictionary(
            m => m.Id,
            m => (IReadOnlyList<MessageSourceDto>)m.Sources.OrderBy(s => s.Marker).Select(s => Resolve(s, documents, headings)).ToList());
    }

    private static MessageSourceDto Resolve(
        MessageSource source, Dictionary<Guid, Domain.Documents.Document> documents, Dictionary<(Guid VersionId, int ChunkIndex), string?> headings)
    {
        if (documents.TryGetValue(source.DocumentId, out var document)
            && document.Versions.FirstOrDefault(v => v.Id == source.VersionId) is { } version
            && DocumentRules.Downloadable.Contains(version.Status))
        {
            headings.TryGetValue((source.VersionId, source.ChunkIndex), out var heading);
            return new MessageSourceDto(
                source.Marker, source.DocumentId, true, document.Title, source.VersionId, version.VersionNumber,
                source.PageStart, source.PageEnd, heading, document.IndexedVersionId != source.VersionId);
        }

        return new MessageSourceDto(source.Marker, source.DocumentId, false, null, source.VersionId, null, null, null, null, false);
    }
}
