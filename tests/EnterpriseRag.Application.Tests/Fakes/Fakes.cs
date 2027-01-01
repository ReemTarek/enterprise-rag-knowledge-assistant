using System.Reflection;
using System.Text.Json;
using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Domain.Audit;
using EnterpriseRag.Domain.Conversations;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Domain.Identity;
using EnterpriseRag.Domain.Indexing;
using EnterpriseRag.Domain.KnowledgeBases;

namespace EnterpriseRag.Application.Tests.Fakes;

public sealed class FakeClock(DateTime utcNow) : IDateTimeProvider
{
    public DateTime UtcNow { get; private set; } = utcNow;

    public void Advance(TimeSpan by) => UtcNow += by;
}

public sealed class FakeCurrentUser : ICurrentUserService
{
    public Guid? UserGuid { get; private set; }

    public bool IsAdmin { get; private set; }

    public string? UserId => UserGuid?.ToString();

    public void Set(Guid? userId, bool isAdmin)
    {
        UserGuid = userId;
        IsAdmin = isAdmin;
    }
}

/// <summary>LINQ-to-objects stand-in for the EF Core backed persistence port.</summary>
public sealed class InMemoryAppDbContext : IAppDbContext
{
    private readonly List<User> _users = [];
    private readonly List<KnowledgeBase> _knowledgeBases = [];
    private readonly List<RefreshToken> _refreshTokens = [];
    private readonly List<AuditLog> _auditLogs = [];
    private readonly List<IndexConfiguration> _indexConfigurations = [];
    private readonly List<DocumentChunk> _documentChunks = [];
    private readonly List<Conversation> _conversations = [];
    private readonly List<ChatMessage> _chatMessages = [];

    public IQueryable<User> Users => _users.AsQueryable();

    public IQueryable<KnowledgeBase> KnowledgeBases => _knowledgeBases.AsQueryable();

    public IQueryable<RefreshToken> RefreshTokens => _refreshTokens.AsQueryable();

    public IQueryable<AuditLog> AuditLogs => _auditLogs.AsQueryable();

    public IQueryable<IndexConfiguration> IndexConfigurations => _indexConfigurations.AsQueryable();

    public IQueryable<DocumentChunk> DocumentChunks => _documentChunks.AsQueryable();

    public IQueryable<Conversation> Conversations => _conversations.AsQueryable();

    public IQueryable<ChatMessage> ChatMessages => _chatMessages.AsQueryable();

    // The database cascades conversation -> messages -> sources; this fake does the same.
    public Task<int> RemoveConversationAsync(Guid conversationId, CancellationToken ct)
    {
        _chatMessages.RemoveAll(m => m.ConversationId == conversationId);
        return Task.FromResult(_conversations.RemoveAll(c => c.Id == conversationId));
    }

    /// <summary>The lock keys asked for, in order (a test pins that a count-then-insert rule goes through the lock, per user and knowledge base).</summary>
    public List<string> SerializedKeys { get; } = [];

    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _locks = new();

    // Same contract as the SQL application lock: callers with one key run one after the other; the fake has no transaction to roll back.
    public async Task<T> RunSerializedAsync<T>(string lockKey, Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        lock (SerializedKeys)
        {
            SerializedKeys.Add(lockKey);
        }

        var gate = _locks.GetOrAdd(lockKey, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            return await work(ct);
        }
        finally
        {
            gate.Release();
        }
    }

    public Task<int> RemoveConversationsOfKnowledgeBaseAsync(Guid knowledgeBaseId, CancellationToken ct)
    {
        var ids = _conversations.Where(c => c.KnowledgeBaseId == knowledgeBaseId).Select(c => c.Id).ToHashSet();
        _chatMessages.RemoveAll(m => ids.Contains(m.ConversationId));
        return Task.FromResult(_conversations.RemoveAll(c => ids.Contains(c.Id)));
    }

    private static readonly FieldInfo SourcesField = typeof(ChatMessage).GetField("_sources", BindingFlags.Instance | BindingFlags.NonPublic)!;

    public Task<int> RemoveMessageSourcesOfDocumentAsync(Guid documentId, CancellationToken ct)
    {
        var removed = 0;
        foreach (var message in _chatMessages)
        {
            removed += ((List<MessageSource>)SourcesField.GetValue(message)!).RemoveAll(s => s.DocumentId == documentId);
        }

        return Task.FromResult(removed);
    }

    public Task<int> RemoveChunksOfDocumentAsync(Guid documentId, CancellationToken ct) =>
        Task.FromResult(_documentChunks.RemoveAll(c => c.DocumentId == documentId));

    public IQueryable<KnowledgeBase> AllKnowledgeBases => _knowledgeBases.AsQueryable();

    public Task<int> RemoveChunksOfVersionAsync(Guid versionId, Guid indexConfigurationId, CancellationToken ct) =>
        Task.FromResult(_documentChunks.RemoveAll(c => c.VersionId == versionId && c.IndexConfigurationId == indexConfigurationId));

    // Documents model the EF behaviour the upload compensation depends on: the "database" state is the snapshot taken at
    // the last successful save, and a ConflictException clears the "change tracker" — i.e. every document object is
    // replaced by a fresh copy of the committed state (handlers must re-query, exactly as with EF).
    private List<Document> _documents = [];
    private List<Document> _committedDocuments = [];

    /// <summary>Like the EF port: the soft-delete filter hides deleted documents.</summary>
    public IQueryable<Document> Documents => _documents.Where(d => !d.IsDeleted).AsQueryable();

    public IQueryable<Document> AllDocuments => _documents.AsQueryable();

    /// <summary>Committed (last successfully saved) document state.</summary>
    public IReadOnlyList<Document> CommittedDocuments => _committedDocuments;

    /// <summary>Successful saves only.</summary>
    public int SaveCount { get; private set; }

    /// <summary>Exceptions thrown by the next saves, in order (simulates optimistic-concurrency failures).</summary>
    public Queue<Exception> SaveFailures { get; } = new();

    public void Add<T>(T entity) where T : class
    {
        switch (entity)
        {
            case User u: _users.Add(u); break;
            case KnowledgeBase kb: _knowledgeBases.Add(kb); break;
            case RefreshToken t: _refreshTokens.Add(t); break;
            case AuditLog a: _auditLogs.Add(a); break;
            case Document d: _documents.Add(d); break;
            case IndexConfiguration c: _indexConfigurations.Add(c); break;
            case DocumentChunk k: _documentChunks.Add(k); break;
            case Conversation c: _conversations.Add(c); break;
            case ChatMessage m: _chatMessages.Add(m); break;
            default: throw new NotSupportedException(typeof(T).Name);
        }
    }

    /// <summary>Seeds a document as if another request had already committed it.</summary>
    public void AddCommitted(Document document)
    {
        _documents.Add(document);
        _committedDocuments.Add(Clone(document));
    }

    public void Remove<T>(T entity) where T : class
    {
        switch (entity)
        {
            case Document d: _documents.Remove(d); break;
            default: throw new NotSupportedException(typeof(T).Name);
        }
    }

    public void SetExpectedRowVersion(KnowledgeBase knowledgeBase, byte[] rowVersion)
    {
        if (!knowledgeBase.RowVersion.AsSpan().SequenceEqual(rowVersion))
        {
            throw new ConcurrencyConflictException("The knowledge base was modified by someone else.");
        }
    }

    public void SetExpectedRowVersion(Document document, byte[] rowVersion)
    {
        if (!document.RowVersion.AsSpan().SequenceEqual(rowVersion))
        {
            throw new ConcurrencyConflictException("The document was modified by someone else.");
        }
    }

    public Task<int> SaveChangesAsync(CancellationToken cancellationToken)
    {
        if (SaveFailures.TryDequeue(out var failure))
        {
            if (failure is ConflictException or DependencyUnavailableException) // the EF context clears its change tracker for both
            {
                _documents = _committedDocuments.Select(Clone).ToList();
            }

            throw failure;
        }

        // The filtered unique indexes of the real database: at most one Active and one Building index configuration.
        if (_indexConfigurations.Count(c => c.Status == IndexConfigurationStatus.Active) > 1
            || _indexConfigurations.Count(c => c.Status == IndexConfigurationStatus.Building) > 1)
        {
            throw new ConflictException("The record conflicts with an existing record.");
        }

        SaveCount++;
        foreach (var document in _documents.Where(d => d.RowVersion.Length == 0))
        {
            document.RowVersion = BitConverter.GetBytes((long)SaveCount); // the database assigns a rowversion on insert
        }

        _committedDocuments = _documents.Select(Clone).ToList();
        return Task.FromResult(1);
    }

    private static readonly MethodInfo MemberwiseCloneMethod =
        typeof(object).GetMethod("MemberwiseClone", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static readonly FieldInfo VersionsField =
        typeof(Document).GetField("_versions", BindingFlags.Instance | BindingFlags.NonPublic)!;

    private static Document Clone(Document source)
    {
        var copy = (Document)MemberwiseCloneMethod.Invoke(source, null)!;
        var versions = source.Versions.Select(v => (DocumentVersion)MemberwiseCloneMethod.Invoke(v, null)!).ToList();
        VersionsField.SetValue(copy, versions);
        return copy;
    }
}

public sealed class InMemoryQueryExecutor : IAsyncQueryExecutor
{
    public Task<List<T>> ToListAsync<T>(IQueryable<T> query, CancellationToken cancellationToken) =>
        Task.FromResult(query.ToList());

    public Task<T?> FirstOrDefaultAsync<T>(IQueryable<T> query, CancellationToken cancellationToken) =>
        Task.FromResult(query.FirstOrDefault());

    public Task<bool> AnyAsync<T>(IQueryable<T> query, CancellationToken cancellationToken) =>
        Task.FromResult(query.Any());

    public Task<int> CountAsync<T>(IQueryable<T> query, CancellationToken cancellationToken) =>
        Task.FromResult(query.Count());
}

public sealed class FakePasswordHasher : IPasswordHasher
{
    private int _generated;

    public int VerifyCount { get; private set; }

    public string Hash(string password) => "hashed:" + password;

    public bool Verify(string hash, string password)
    {
        VerifyCount++;
        return hash == "hashed:" + password;
    }

    public string GenerateTemporaryPassword() => $"Temp-Pass-{++_generated:D4}-Xy9";
}

public sealed class FakeTokenService(IDateTimeProvider clock) : ITokenService
{
    private int _issued;

    public AccessToken CreateAccessToken(User user) =>
        new($"access-{user.Id}-{++_issued}", clock.UtcNow.AddMinutes(15));

    public RefreshTokenIssue CreateRefreshToken()
    {
        var raw = $"refresh-{++_issued}";
        return new RefreshTokenIssue(raw, HashRefreshToken(raw), clock.UtcNow.AddDays(7));
    }

    public string HashRefreshToken(string raw) => "sha:" + raw;
}

public sealed record AuditEntry(string Action, string? TargetType, string? TargetId, string? DetailsJson);

public sealed class FakeAuditLogger : IAuditLogger
{
    public List<AuditEntry> Entries { get; } = [];

    public Task LogAsync(string action, string? targetType, string? targetId, object? details, CancellationToken cancellationToken)
    {
        Entries.Add(new AuditEntry(action, targetType, targetId, details is null ? null : JsonSerializer.Serialize(details)));
        return Task.CompletedTask;
    }
}
