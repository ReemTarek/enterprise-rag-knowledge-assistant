using EnterpriseRag.Domain.Audit;
using EnterpriseRag.Domain.Conversations;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Domain.Identity;
using EnterpriseRag.Domain.Indexing;
using EnterpriseRag.Domain.KnowledgeBases;

namespace EnterpriseRag.Application.Abstractions;

/// <summary>
/// Narrow persistence port. Implemented by the EF Core <c>AppDbContext</c> in Infrastructure; Application never sees EF types.
/// Queries are executed through <see cref="IAsyncQueryExecutor"/>. Entities returned by queries are tracked, so mutating
/// them and calling <see cref="SaveChangesAsync"/> persists the change.
/// </summary>
public interface IAppDbContext
{
    IQueryable<User> Users { get; }

    /// <summary>Knowledge-base aggregates; implementations must load <see cref="KnowledgeBase.Members"/>.</summary>
    IQueryable<KnowledgeBase> KnowledgeBases { get; }

    IQueryable<RefreshToken> RefreshTokens { get; }

    IQueryable<AuditLog> AuditLogs { get; }

    /// <summary>
    /// Live (not soft-deleted) document aggregates; implementations must load <see cref="Document.Versions"/>. Handlers still
    /// scope every lookup by knowledge base AND document id.
    /// </summary>
    IQueryable<Document> Documents { get; }

    /// <summary>
    /// Every document INCLUDING soft-deleted ones (the soft-delete filter is bypassed), with versions loaded. For the
    /// system purge only — never use it to serve a user request.
    /// </summary>
    IQueryable<Document> AllDocuments { get; }

    /// <summary>Embedding model / dimension / chunking recipes and their vector collections (at most one Active, one Building).</summary>
    IQueryable<IndexConfiguration> IndexConfigurations { get; }

    /// <summary>Chunk metadata (no text): which version produced which chunk under which index configuration.</summary>
    IQueryable<DocumentChunk> DocumentChunks { get; }

    /// <summary>
    /// Deletes, immediately and without tracking, the chunk rows of one version under one index configuration (a retry or
    /// rebuild of that version). Returns the number of rows deleted. Other versions and other configurations are untouched.
    /// </summary>
    Task<int> RemoveChunksOfVersionAsync(Guid versionId, Guid indexConfigurationId, CancellationToken ct);

    /// <summary>Deletes, immediately and without tracking, every chunk row of a document under every index configuration (delete and purge). Returns the number of rows deleted.</summary>
    Task<int> RemoveChunksOfDocumentAsync(Guid documentId, CancellationToken ct);

    /// <summary>Every knowledge base INCLUDING soft-deleted ones (members not loaded). For the system purge only - never use it to serve a user request.</summary>
    IQueryable<KnowledgeBase> AllKnowledgeBases { get; }

    /// <summary>Saved conversations. Handlers always filter by knowledge base AND owner: a conversation is readable by its author only.</summary>
    IQueryable<Conversation> Conversations { get; }

    /// <summary>Saved messages with their <see cref="ChatMessage.Sources"/> loaded.</summary>
    IQueryable<ChatMessage> ChatMessages { get; }

    /// <summary>Hard-deletes, immediately and without tracking, one conversation with its messages and source rows. Returns the conversations deleted (0 or 1).</summary>
    Task<int> RemoveConversationAsync(Guid conversationId, CancellationToken ct);

    /// <summary>Hard-deletes every conversation of a knowledge base with its messages and source rows (the purge of a knowledge base past its grace window). Returns the conversations deleted.</summary>
    Task<int> RemoveConversationsOfKnowledgeBaseAsync(Guid knowledgeBaseId, CancellationToken ct);

    /// <summary>Deletes the source rows that cite a document (the document was purged); the messages stay. Returns the rows deleted.</summary>
    Task<int> RemoveMessageSourcesOfDocumentAsync(Guid documentId, CancellationToken ct);

    /// <summary>
    /// Runs <paramref name="work"/> while holding an exclusive lock named <paramref name="lockKey"/> inside one database transaction:
    /// concurrent callers with the same key run one after the other (across processes too), and the work (its queries and its
    /// <see cref="SaveChangesAsync"/>) commits before the next caller starts, so a count-then-insert rule cannot be overshot by a race.
    /// A failure rolls the transaction back and the lock is released either way. Different keys do not block each other. The key must not contain user text.
    /// </summary>
    Task<T> RunSerializedAsync<T>(string lockKey, Func<CancellationToken, Task<T>> work, CancellationToken ct);

    void Add<T>(T entity) where T : class;

    /// <summary>
    /// Marks an entity (and, for an aggregate root, its owned children) for deletion at the next
    /// <see cref="SaveChangesAsync"/>. Hard delete: used only by the document purge after the grace window.
    /// </summary>
    void Remove<T>(T entity) where T : class;

    /// <summary>
    /// Declares the row version the client last saw (If-Match) for optimistic concurrency. On a mismatch with the loaded
    /// entity the implementation throws <see cref="Common.ConcurrencyConflictException"/> immediately - even when the
    /// request changes nothing - and also when the row changes between load and <see cref="SaveChangesAsync"/>.
    /// Concurrency failures on entities without a declared row version are plain <see cref="Common.ConflictException"/>s.
    /// </summary>
    void SetExpectedRowVersion(KnowledgeBase knowledgeBase, byte[] rowVersion);

    /// <summary>Same contract as the knowledge-base overload, for a document (rename with If-Match).</summary>
    void SetExpectedRowVersion(Document document, byte[] rowVersion);

    /// <summary>
    /// Persists tracked changes. Implementations MUST throw <see cref="Common.ConflictException"/> (never a provider
    /// exception) when an optimistic-concurrency check fails — including a <see cref="RefreshToken"/> rotation race,
    /// where two requests revoke the same still-active token (e.g. via a concurrency token or a conditional
    /// <c>UPDATE ... WHERE RevokedAt IS NULL</c> that must affect exactly one row). After throwing, the failed changes
    /// must not be re-sent by the next save (e.g. detach/reload them), so a follow-up save — such as the refresh
    /// handler revoking the token family — can succeed. The EF implementation does this with
    /// <c>ChangeTracker.Clear()</c>: after a conflict (409 or 412) ALL tracked entities are detached, not only the
    /// failed ones, so a handler that catches the exception must re-query anything it still needs.
    /// </summary>
    Task<int> SaveChangesAsync(CancellationToken cancellationToken);
}
