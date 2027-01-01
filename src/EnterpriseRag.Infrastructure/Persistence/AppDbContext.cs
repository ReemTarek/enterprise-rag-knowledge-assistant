using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Domain.Audit;
using EnterpriseRag.Domain.Conversations;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Domain.Identity;
using EnterpriseRag.Domain.Indexing;
using EnterpriseRag.Domain.KnowledgeBases;
using EnterpriseRag.Infrastructure.Persistence.Configurations;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace EnterpriseRag.Infrastructure.Persistence;

public class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options), IAppDbContext
{
    // SQL Server: 2601 = duplicate key in unique index, 2627 = unique/primary key constraint violation.
    private const int DuplicateKeyInUniqueIndex = 2601;
    private const int UniqueConstraintViolation = 2627;

    public DbSet<AuditLog> AuditLogs => Set<AuditLog>();

    public DbSet<User> Users => Set<User>();

    public DbSet<KnowledgeBase> KnowledgeBases => Set<KnowledgeBase>();

    public DbSet<KnowledgeBaseUser> KnowledgeBaseUsers => Set<KnowledgeBaseUser>();

    public DbSet<RefreshToken> RefreshTokens => Set<RefreshToken>();

    public DbSet<Document> Documents => Set<Document>();

    public DbSet<DocumentVersion> DocumentVersions => Set<DocumentVersion>();

    public DbSet<IndexConfiguration> IndexConfigurations => Set<IndexConfiguration>();

    public DbSet<DocumentChunk> DocumentChunks => Set<DocumentChunk>();

    public DbSet<Conversation> Conversations => Set<Conversation>();

    public DbSet<ChatMessage> ChatMessages => Set<ChatMessage>();

    public DbSet<MessageSource> MessageSources => Set<MessageSource>();

    IQueryable<User> IAppDbContext.Users => Users;

    // The port promises whole aggregates: members are always loaded (and membership predicates translate to SQL).
    IQueryable<KnowledgeBase> IAppDbContext.KnowledgeBases => KnowledgeBases.Include(k => k.Members);

    IQueryable<RefreshToken> IAppDbContext.RefreshTokens => RefreshTokens;

    IQueryable<IndexConfiguration> IAppDbContext.IndexConfigurations => IndexConfigurations;

    IQueryable<DocumentChunk> IAppDbContext.DocumentChunks => DocumentChunks;

    IQueryable<Conversation> IAppDbContext.Conversations => Conversations;

    // Sources are part of the message: always loaded.
    IQueryable<ChatMessage> IAppDbContext.ChatMessages => ChatMessages.Include(m => m.Sources);

    // Hard deletes in one statement each; the database cascades conversation -> messages -> sources.
    Task<int> IAppDbContext.RemoveConversationAsync(Guid conversationId, CancellationToken ct) =>
        Conversations.Where(c => c.Id == conversationId).ExecuteDeleteAsync(ct);

    Task<int> IAppDbContext.RemoveConversationsOfKnowledgeBaseAsync(Guid knowledgeBaseId, CancellationToken ct) =>
        Conversations.Where(c => c.KnowledgeBaseId == knowledgeBaseId).ExecuteDeleteAsync(ct);

    Task<int> IAppDbContext.RemoveMessageSourcesOfDocumentAsync(Guid documentId, CancellationToken ct) =>
        MessageSources.Where(s => s.DocumentId == documentId).ExecuteDeleteAsync(ct);

    Task<int> IAppDbContext.RemoveChunksOfVersionAsync(Guid versionId, Guid indexConfigurationId, CancellationToken ct) =>
        DocumentChunks.Where(c => c.VersionId == versionId && c.IndexConfigurationId == indexConfigurationId).ExecuteDeleteAsync(ct);

    Task<int> IAppDbContext.RemoveChunksOfDocumentAsync(Guid documentId, CancellationToken ct) =>
        DocumentChunks.Where(c => c.DocumentId == documentId).ExecuteDeleteAsync(ct);

    // Purge only: bypasses the soft-delete filter.
    IQueryable<KnowledgeBase> IAppDbContext.AllKnowledgeBases => KnowledgeBases.IgnoreQueryFilters();

    IQueryable<AuditLog> IAppDbContext.AuditLogs => AuditLogs;

    // Whole aggregates (versions always loaded); the soft-delete filter applies.
    IQueryable<Document> IAppDbContext.Documents => Documents.Include(d => d.Versions);

    // Purge only: bypasses the soft-delete filter.
    IQueryable<Document> IAppDbContext.AllDocuments => Documents.IgnoreQueryFilters().Include(d => d.Versions);

    // sp_getapplock with an owner of Transaction: the lock lives exactly as long as the transaction (commit, rollback and a dropped
    // connection all release it). A waiter gives up after LockWaitMilliseconds with a retryable dependency error instead of hanging.
    private const int LockWaitMilliseconds = 10_000;

    async Task<T> IAppDbContext.RunSerializedAsync<T>(string lockKey, Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        try
        {
            await using var transaction = await Database.BeginTransactionAsync(ct);
            var result = new SqlParameter("@result", System.Data.SqlDbType.Int) { Direction = System.Data.ParameterDirection.Output };
            await Database.ExecuteSqlRawAsync(
                "EXEC @result = sp_getapplock @Resource = @resource, @LockMode = N'Exclusive', @LockOwner = N'Transaction', @LockTimeout = @timeout",
                [result, new SqlParameter("@resource", lockKey), new SqlParameter("@timeout", LockWaitMilliseconds)],
                ct);
            if ((int)result.Value < 0)
            {
                throw new DependencyUnavailableException(FailureReasonCodes.DatabaseUnavailable); // timed out, deadlock victim or cancelled
            }

            var value = await work(ct);
            await transaction.CommitAsync(ct);
            return value;
        }
        catch (Exception ex) when (DatabaseFailures.IsDatabaseFailure(ex))
        {
            ChangeTracker.Clear();
            throw DatabaseFailures.ToDependencyUnavailable(ex);
        }
    }

    void IAppDbContext.Add<T>(T entity) => Set<T>().Add(entity);

    void IAppDbContext.Remove<T>(T entity) => Set<T>().Remove(entity);

    private const string StaleMessage = "The record was modified by another request. Reload it and try again.";

    public const string DuplicateDocumentContentMessage = "A document with the same content already exists in this knowledge base.";

    // Entities whose row version the CLIENT supplied (If-Match). Only their concurrency failures are 412s.
    private readonly HashSet<object> _clientPreconditioned = new(ReferenceEqualityComparer.Instance);

    /// <summary>
    /// Compares the client's row version with the loaded one immediately (EF sends no UPDATE when nothing changed, so
    /// a stale precondition could otherwise pass), then makes it the original value so a change committed between
    /// load and save is caught by the UPDATE's WHERE clause. Either way: <see cref="ConcurrencyConflictException"/>.
    /// </summary>
    public void SetExpectedRowVersion(KnowledgeBase knowledgeBase, byte[] rowVersion) =>
        SetExpectedRowVersion(knowledgeBase, nameof(KnowledgeBase.RowVersion), rowVersion);

    /// <inheritdoc cref="SetExpectedRowVersion(KnowledgeBase, byte[])"/>
    public void SetExpectedRowVersion(Document document, byte[] rowVersion) =>
        SetExpectedRowVersion(document, nameof(Document.RowVersion), rowVersion);

    private void SetExpectedRowVersion<TEntity>(TEntity entity, string propertyName, byte[] rowVersion)
        where TEntity : class
    {
        var property = Entry(entity).Property<byte[]>(propertyName);
        if (!property.OriginalValue.AsSpan().SequenceEqual(rowVersion))
        {
            throw new ConcurrencyConflictException(StaleMessage);
        }

        property.OriginalValue = rowVersion;
        _clientPreconditioned.Add(entity);
    }

    /// <summary>
    /// Persists tracked changes. A concurrency failure on an entity whose row version the client supplied
    /// (<see cref="SetExpectedRowVersion"/>, i.e. If-Match) surfaces as <see cref="ConcurrencyConflictException"/>
    /// (412); any other concurrency failure (e.g. two concurrent membership changes, a refresh-token rotation race)
    /// and unique-key violations as <see cref="ConflictException"/> (409). In every case the change tracker is
    /// cleared so the failed changes are never re-sent by a later save in the same scope (entities must be
    /// re-queried afterwards).
    /// </summary>
    public override async Task<int> SaveChangesAsync(bool acceptAllChangesOnSuccess, CancellationToken cancellationToken = default)
    {
        try
        {
            return await base.SaveChangesAsync(acceptAllChangesOnSuccess, cancellationToken);
        }
        catch (DbUpdateConcurrencyException ex)
        {
            // Only a client-supplied precondition (If-Match) failing is a 412; losing any other race is a 409.
            var clientPrecondition = ex.Entries.Any(e => _clientPreconditioned.Contains(e.Entity));
            ChangeTracker.Clear();
            _clientPreconditioned.Clear();
            throw clientPrecondition
                ? new ConcurrencyConflictException(StaleMessage)
                : new ConflictException(StaleMessage);
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException sql
                                           && sql.Number is DuplicateKeyInUniqueIndex or UniqueConstraintViolation)
        {
            ChangeTracker.Clear();
            _clientPreconditioned.Clear();
            throw new ConflictException(
                sql.Message.Contains(UserConfiguration.EmailIndexName, StringComparison.Ordinal)
                    ? "A user with this email address already exists."
                    : sql.Message.Contains(DocumentVersionConfiguration.ActiveHashIndexName, StringComparison.Ordinal)
                        ? DuplicateDocumentContentMessage
                        : "The record conflicts with an existing record.");
        }
        catch (Exception ex) when (DatabaseFailures.IsDatabaseFailure(ex))
        {
            // Not a conflict: the statement failed or the server is unreachable. Retryable infrastructure error, not a document problem.
            ChangeTracker.Clear();
            _clientPreconditioned.Clear();
            throw DatabaseFailures.ToDependencyUnavailable(ex);
        }
    }

    protected override void ConfigureConventions(ModelConfigurationBuilder configurationBuilder) =>
        configurationBuilder.ApplyUtcDateTimeConvention();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.ApplyConfigurationsFromAssembly(typeof(AppDbContext).Assembly);
        modelBuilder.ApplySoftDeleteFilter();
    }
}
