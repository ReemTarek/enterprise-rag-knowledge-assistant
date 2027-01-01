using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Conversations;
using EnterpriseRag.Domain.Conversations;
using EnterpriseRag.Domain.Identity;
using EnterpriseRag.Domain.KnowledgeBases;
using EnterpriseRag.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseRag.Infrastructure.Tests.Persistence;

[Collection(SqlServerCollection.Name)]
public sealed class ConversationPersistenceTests(SqlServerFixture fixture)
{
    private const string LastMigrationBeforeConversations = "20261228162936_AddIndexingState";
    private const string MigrationBeforeTheTextConstraint = "20270101170106_AddConversations";
    private static readonly DateTime Now = new(2027, 1, 2, 9, 10, 11, DateTimeKind.Utc);

    private readonly Guid _userId = Guid.CreateVersion7();

    private ServiceProvider Provider(string connectionString) =>
        InfrastructureHarness.Build(connectionString, new FakeDateTimeProvider(Now), currentUserId: _userId.ToString());

    private async Task<ServiceProvider> MigratedAsync()
    {
        var sp = Provider(fixture.NewDatabaseConnectionString());
        await InfrastructureHarness.MigrateAsync(sp);
        return sp;
    }

    private static async Task InScopeAsync(IServiceProvider sp, Func<AppDbContext, IServiceProvider, Task> action)
    {
        await using var scope = sp.CreateAsyncScope();
        await action(scope.ServiceProvider.GetRequiredService<AppDbContext>(), scope.ServiceProvider);
    }

    private async Task<(Guid Kb, Conversation Conversation)> SeedAsync(IServiceProvider sp, bool withUser = true)
    {
        var kb = KnowledgeBase.Create("Docs " + Guid.NewGuid().ToString("N"), null, _userId);
        var conversation = Conversation.Create(kb.Id, _userId, Now);
        await InScopeAsync(sp, async (db, _) =>
        {
            if (withUser && !await db.Users.AnyAsync(u => u.Id == _userId))
            {
                var user = User.Create($"u-{Guid.NewGuid():N}@example.com", "User", "hash", GlobalRole.User, false);
                user.Id = _userId;
                db.Users.Add(user);
            }

            db.KnowledgeBases.Add(kb);
            db.Conversations.Add(conversation);
            await db.SaveChangesAsync();
        });
        return (kb.Id, conversation);
    }

    private static async Task<ChatMessage> AddTurnAsync(IServiceProvider sp, Guid conversationId, Guid documentId, DateTime at, string text = "25 days [1].")
    {
        var question = ChatMessage.CreateUser(conversationId, "How many days?", "en", at);
        var source = MessageSource.Create(1, documentId, Guid.NewGuid(), 3, 1, 2, 0.75f); // the document does not exist: there is no FK
        var answer = ChatMessage.CreateAssistantComplete(conversationId, text, "en", false, "answer-v2", [source], at);
        await InScopeAsync(sp, async (db, _) =>
        {
            db.ChatMessages.AddRange(question, answer);
            await db.SaveChangesAsync();
        });
        return answer;
    }

    private static async Task<List<string>> RowsAsync(AppDbContext db, string sql) =>
        await db.Database.SqlQueryRaw<string>(sql).ToListAsync();

    [Fact]
    public async Task Migration_AddConversations_CreatesTablesAndIndexes()
    {
        await using var sp = await MigratedAsync();

        await InScopeAsync(sp, async (db, _) =>
        {
            Assert.Equal(["ChatMessages", "Conversations", "MessageSources"],
                await RowsAsync(db, "SELECT TABLE_NAME AS Value FROM INFORMATION_SCHEMA.TABLES WHERE TABLE_NAME IN ('Conversations','ChatMessages','MessageSources') ORDER BY TABLE_NAME"));
            var indexes = await RowsAsync(db, "SELECT name AS Value FROM sys.indexes WHERE name LIKE 'IX_Conversations%' OR name LIKE 'IX_ChatMessages%' OR name LIKE 'IX_MessageSources%' ORDER BY name");
            Assert.Contains("IX_Conversations_KnowledgeBaseId_OwnerUserId_UpdatedAt", indexes);
            Assert.Contains("IX_ChatMessages_ConversationId_CreatedAt", indexes);
            Assert.Contains("IX_MessageSources_DocumentId", indexes);

            // Key (MessageId, Marker) in that order.
            Assert.Equal(["MessageId", "Marker"], await RowsAsync(db, """
                SELECT c.name AS Value FROM sys.indexes i
                JOIN sys.index_columns ic ON ic.object_id = i.object_id AND ic.index_id = i.index_id
                JOIN sys.columns c ON c.object_id = ic.object_id AND c.column_id = ic.column_id
                WHERE i.object_id = OBJECT_ID('MessageSources') AND i.is_primary_key = 1 ORDER BY ic.key_ordinal
                """));
            Assert.Equal(["-1"], await RowsAsync(db, "SELECT CAST(max_length AS nvarchar(10)) AS Value FROM sys.columns WHERE object_id = OBJECT_ID('ChatMessages') AND name = 'Content'"));
            Assert.Equal(["0"], await RowsAsync(db, "SELECT CAST(is_nullable AS nvarchar(10)) AS Value FROM sys.columns WHERE object_id = OBJECT_ID('ChatMessages') AND name = 'Content'"));
            Assert.False(db.Database.HasPendingModelChanges());

            // Foreign keys: exactly these four, and nothing from MessageSources to Documents or DocumentVersions.
            var foreignKeys = await RowsAsync(db, """
                SELECT CONCAT(OBJECT_NAME(parent_object_id), '->', OBJECT_NAME(referenced_object_id), ':', delete_referential_action_desc) AS Value
                FROM sys.foreign_keys
                WHERE OBJECT_NAME(parent_object_id) IN ('Conversations','ChatMessages','MessageSources') ORDER BY 1
                """);
            Assert.Equal(
                [
                    "ChatMessages->Conversations:CASCADE",
                    "Conversations->KnowledgeBases:NO_ACTION",
                    "Conversations->Users:NO_ACTION",
                    "MessageSources->ChatMessages:CASCADE",
                ],
                foreignKeys);
        });
    }

    [Fact]
    public async Task Conversation_Delete_CascadesMessagesAndSources()
    {
        await using var sp = await MigratedAsync();
        var (_, conversation) = await SeedAsync(sp);
        var (_, other) = await SeedAsync(sp);
        await AddTurnAsync(sp, conversation.Id, Guid.NewGuid(), Now);
        await AddTurnAsync(sp, other.Id, Guid.NewGuid(), Now);

        await InScopeAsync(sp, async (db, scope) =>
        {
            var removed = await scope.GetRequiredService<IAppDbContext>().RemoveConversationAsync(conversation.Id, CancellationToken.None);

            Assert.Equal(1, removed);
            Assert.Equal(2, await db.ChatMessages.CountAsync());
            Assert.Equal(1, await db.MessageSources.CountAsync());
            Assert.Equal([other.Id], await db.Conversations.Select(c => c.Id).ToListAsync());
            Assert.All(await db.ChatMessages.ToListAsync(), m => Assert.Equal(other.Id, m.ConversationId));
        });
    }

    [Fact]
    public async Task MessageSource_HasNoForeignKeyToDocumentsOrVersions()
    {
        await using var sp = await MigratedAsync();

        await InScopeAsync(sp, (db, _) =>
        {
            var foreignKeys = db.Model.FindEntityType(typeof(MessageSource))!.GetForeignKeys().ToList();

            var only = Assert.Single(foreignKeys);
            Assert.Equal(typeof(ChatMessage), only.PrincipalEntityType.ClrType);
            Assert.Equal(["MessageId"], only.Properties.Select(p => p.Name));
            var names = typeof(MessageSource).GetProperties().Select(p => p.Name);
            Assert.DoesNotContain(names, n => n is "Title" or "Heading" or "Text" or "Content");
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task MessageSource_OfAMissingDocument_IsAccepted_BecauseThereIsNoForeignKey()
    {
        await using var sp = await MigratedAsync();
        var (_, conversation) = await SeedAsync(sp);

        var answer = await AddTurnAsync(sp, conversation.Id, Guid.NewGuid(), Now); // the document and version never existed

        await InScopeAsync(sp, async (db, _) =>
        {
            var stored = await db.ChatMessages.Include(m => m.Sources).SingleAsync(m => m.Id == answer.Id);
            var source = Assert.Single(stored.Sources);
            Assert.Equal((1, 3, 1, 2, 0.75f), (source.Marker, source.ChunkIndex, source.PageStart, source.PageEnd, source.Score));
            Assert.Equal(stored.Id, source.MessageId);
        });
    }

    [Fact]
    public async Task EnumsAreStoredAsNames_AndCancelledAndFailedHoldNoText()
    {
        await using var sp = await MigratedAsync();
        var (_, conversation) = await SeedAsync(sp);
        await InScopeAsync(sp, async (db, _) =>
        {
            db.ChatMessages.AddRange(
                ChatMessage.CreateUser(conversation.Id, "q", "ar", Now),
                ChatMessage.CreateAssistantCancelled(conversation.Id, "ar", "answer-v2", Now),
                ChatMessage.CreateAssistantFailed(conversation.Id, "ar", "answer-v2", "timeout", Now));
            await db.SaveChangesAsync();
            Assert.Equal(["Assistant/Cancelled//", "Assistant/Failed//timeout", "User/Complete/q/"],
                await RowsAsync(db, "SELECT CONCAT(Role, '/', Status, '/', Content, '/', COALESCE(FailureCode, '')) AS Value FROM ChatMessages ORDER BY 1"));
        });
    }

    [Fact]
    public async Task Handlers_OnRealSql_ListMine_CountMessages_AndOrderAQuestionBeforeItsAnswer()
    {
        await using var sp = await MigratedAsync();
        var (kbId, conversation) = await SeedAsync(sp);
        // The knowledge base needs its Owner membership for the access policy; KnowledgeBase.Create already made _userId the owner.
        var answer = await AddTurnAsync(sp, conversation.Id, Guid.NewGuid(), Now); // the question and the answer share a timestamp
        await AddTurnAsync(sp, conversation.Id, Guid.NewGuid(), Now.AddSeconds(5), "second [1].");

        await InScopeAsync(sp, async (_, scope) =>
        {
            var list = await scope.GetRequiredService<ListConversationsHandler>().HandleAsync(new ListConversationsQuery(kbId, 1, 20), CancellationToken.None);
            var messages = await scope.GetRequiredService<ListMessagesHandler>().HandleAsync(new ListMessagesQuery(kbId, conversation.Id, 1, 20), CancellationToken.None);

            Assert.Equal(4, Assert.Single(list.Items).MessageCount);
            Assert.Equal(["User", "Assistant", "User", "Assistant"], messages.Items.Select(m => m.Role));
            Assert.Equal(answer.Id, messages.Items[1].Id);
            Assert.All(messages.Items.Where(m => m.Role == "Assistant"), m => Assert.False(Assert.Single(m.Sources).Available)); // no such document
        });
    }

    [Fact]
    public async Task Create_ManyParallelCreatesAtNinetyNine_NeverExceedTheLimitOfOneHundred()
    {
        const int parallel = 40;
        await using var sp = await MigratedAsync();
        var (kbId, _) = await SeedAsync(sp); // one conversation exists
        await InScopeAsync(sp, async (db, _) =>
        {
            db.Conversations.AddRange(Enumerable.Range(0, ConversationLimits.MaxConversationsPerUserPerKb - 2).Select(_ => Conversation.Create(kbId, _userId, Now)));
            await db.SaveChangesAsync();
            Assert.Equal(ConversationLimits.MaxConversationsPerUserPerKb - 1, await db.Conversations.CountAsync(c => c.OwnerUserId == _userId && c.KnowledgeBaseId == kbId));
        });

        var start = new TaskCompletionSource();
        var attempts = Enumerable.Range(0, parallel).Select(async _ =>
        {
            await start.Task;
            try
            {
                await using var scope = sp.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<CreateConversationHandler>().HandleAsync(new CreateConversationCommand(kbId), CancellationToken.None);
                return "created";
            }
            catch (CodedConflictException ex)
            {
                return ex.Code;
            }
        }).ToList();
        start.SetResult();
        var outcomes = await Task.WhenAll(attempts);

        Assert.Equal(1, outcomes.Count(o => o == "created"));
        Assert.Equal(parallel - 1, outcomes.Count(o => o == ConversationCodes.ConversationLimit));
        await InScopeAsync(sp, async (db, _) =>
            Assert.Equal(ConversationLimits.MaxConversationsPerUserPerKb, await db.Conversations.CountAsync(c => c.OwnerUserId == _userId && c.KnowledgeBaseId == kbId)));
    }

    private static Task<int> InsertMessageSqlAsync(AppDbContext db, Guid conversationId, string status, string content, string? code) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO ChatMessages (Id, ConversationId, Role, Content, Language, Status, InsufficientInformation, PromptVersion, FailureCode, CreatedAt)
            VALUES ({Guid.CreateVersion7()}, {conversationId}, 'Assistant', {content}, 'en', {status}, 0, 'answer-v2', {code}, {Now})
            """);

    [Theory]
    [InlineData("Failed", "chat_unavailable")]
    [InlineData("Cancelled", null)]
    public async Task Database_RejectsTextOnACancelledOrFailedMessage(string status, string? code)
    {
        await using var sp = await MigratedAsync();
        var (_, conversation) = await SeedAsync(sp);

        await InScopeAsync(sp, async (db, _) =>
        {
            await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() => InsertMessageSqlAsync(db, conversation.Id, status, "half streamed text", code));
            Assert.Equal(1, await InsertMessageSqlAsync(db, conversation.Id, status, string.Empty, code)); // no text is fine
            Assert.Equal(1, await InsertMessageSqlAsync(db, conversation.Id, "Complete", "a real answer [1].", null));
            Assert.Equal(2, await db.ChatMessages.CountAsync());
        });
    }

    [Fact]
    public async Task Database_RejectsAnUpdateThatPutsTextOnAFailedMessage()
    {
        await using var sp = await MigratedAsync();
        var (_, conversation) = await SeedAsync(sp);

        await InScopeAsync(sp, async (db, _) =>
        {
            await InsertMessageSqlAsync(db, conversation.Id, "Failed", string.Empty, "timeout");
            await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(() =>
                db.Database.ExecuteSqlRawAsync("UPDATE ChatMessages SET Content = N'leaked' WHERE Status = 'Failed'"));
        });
    }

    [Fact]
    public async Task MigrationUpgrade_TextConstraint_KeepsCompleteRowsAndBlanksLegacyTextOnNonCompleteRows()
    {
        await using var sp = Provider(fixture.NewDatabaseConnectionString());
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.GetService<IMigrator>().MigrateAsync(MigrationBeforeTheTextConstraint);
        var (kbId, conversationId) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO Users (Id, Email, DisplayName, PasswordHash, GlobalRole, IsActive, MustChangePassword, FailedLoginCount, CreatedAt, IsDeleted)
            VALUES ({_userId}, 'owner@example.com', 'Owner', 'hash', 'User', 1, 0, 0, {Now}, 0)
            """);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO KnowledgeBases (Id, Name, PermissionVersion, CreatedAt, IsDeleted) VALUES ({kbId}, 'Legacy KB', 1, {Now}, 0)
            """);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO Conversations (Id, KnowledgeBaseId, OwnerUserId, Title, CreatedAt, UpdatedAt) VALUES ({conversationId}, {kbId}, {_userId}, N'', {Now}, {Now})
            """);
        await InsertMessageSqlAsync(db, conversationId, "Complete", "25 days [1].", null);
        await InsertMessageSqlAsync(db, conversationId, "Failed", "legacy partial text", "timeout"); // impossible through the domain, possible in old data

        await db.GetService<IMigrator>().MigrateAsync(null);

        Assert.Equal(["25 days [1].", ""], await RowsAsync(db, "SELECT Content AS Value FROM ChatMessages ORDER BY Status"));
        Assert.False(db.Database.HasPendingModelChanges());
    }

    [Fact]
    public async Task PurgeSql_DeletesConversationsOfADeletedKnowledgeBase()
    {
        await using var sp = await MigratedAsync();
        var (expiredKb, expired) = await SeedAsync(sp);
        var (_, kept) = await SeedAsync(sp);
        await AddTurnAsync(sp, expired.Id, Guid.NewGuid(), Now);
        await AddTurnAsync(sp, kept.Id, Guid.NewGuid(), Now);

        await InScopeAsync(sp, async (db, scope) =>
        {
            var removed = await scope.GetRequiredService<IAppDbContext>().RemoveConversationsOfKnowledgeBaseAsync(expiredKb, CancellationToken.None);

            Assert.Equal(1, removed);
            Assert.Equal([kept.Id], await db.Conversations.Select(c => c.Id).ToListAsync());
            Assert.Equal(2, await db.ChatMessages.CountAsync());
            Assert.Equal(1, await db.MessageSources.CountAsync());
        });
    }

    [Fact]
    public async Task PurgeSql_DeletesTheSourcesOfADocumentAndKeepsTheMessages()
    {
        await using var sp = await MigratedAsync();
        var (_, conversation) = await SeedAsync(sp);
        var gone = Guid.NewGuid();
        await AddTurnAsync(sp, conversation.Id, gone, Now);
        await AddTurnAsync(sp, conversation.Id, Guid.NewGuid(), Now.AddSeconds(1));

        await InScopeAsync(sp, async (db, scope) =>
        {
            var removed = await scope.GetRequiredService<IAppDbContext>().RemoveMessageSourcesOfDocumentAsync(gone, CancellationToken.None);

            Assert.Equal(1, removed);
            Assert.Equal(4, await db.ChatMessages.CountAsync());
            Assert.Equal(1, await db.MessageSources.CountAsync());
        });
    }

    [Fact]
    public async Task MigrationUpgrade_AddConversations_KeepsExistingRows()
    {
        await using var sp = Provider(fixture.NewDatabaseConnectionString());
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.GetService<IMigrator>().MigrateAsync(LastMigrationBeforeConversations);
        var (kbId, docId, versionId) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO Users (Id, Email, DisplayName, PasswordHash, GlobalRole, IsActive, MustChangePassword, FailedLoginCount, CreatedAt, IsDeleted)
            VALUES ({_userId}, 'owner@example.com', 'Owner', 'hash', 'User', 1, 0, 0, {Now}, 0)
            """);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO KnowledgeBases (Id, Name, PermissionVersion, CreatedAt, IsDeleted) VALUES ({kbId}, 'Legacy KB', 1, {Now}, 0)
            """);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO Documents (Id, KnowledgeBaseId, Title, CurrentVersionId, NextVersionNumber, CreatedAt, IsDeleted)
            VALUES ({docId}, {kbId}, 'Policy', {versionId}, 2, {Now}, 0)
            """);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO DocumentVersions (Id, DocumentId, KnowledgeBaseId, VersionNumber, OriginalFileName, FileType, ContentType, StorageKey, Sha256, SizeBytes, Status, CreatedAt)
            VALUES ({versionId}, {docId}, {kbId}, 1, 'p.txt', 1, 'text/plain; charset=utf-8', {"kb/doc/" + versionId}, {new string('a', 64)}, 10, 4, {Now})
            """);

        await db.GetService<IMigrator>().MigrateAsync(null); // to the latest migration

        Assert.False(db.Database.HasPendingModelChanges());
        Assert.Equal([db.Database.GetMigrations().Last()], await RowsAsync(db, "SELECT TOP 1 MigrationId AS Value FROM __EFMigrationsHistory ORDER BY MigrationId DESC"));
        Assert.Contains(db.Database.GetMigrations(), m => m.EndsWith("_AddConversations", StringComparison.Ordinal));
        Assert.EndsWith("_ChatMessageNonCompleteHasNoText", db.Database.GetMigrations().Last(), StringComparison.Ordinal);
        Assert.Equal(["Legacy KB"], await RowsAsync(db, "SELECT Name AS Value FROM KnowledgeBases"));
        Assert.Equal(["owner@example.com"], await RowsAsync(db, "SELECT Email AS Value FROM Users"));
        Assert.Equal(["Policy"], await RowsAsync(db, "SELECT Title AS Value FROM Documents"));
        Assert.Equal(["1"], await RowsAsync(db, "SELECT CAST(COUNT(*) AS nvarchar(10)) AS Value FROM DocumentVersions"));
        Assert.Equal(["0", "0", "0"], await RowsAsync(db, "SELECT CAST((SELECT COUNT(*) FROM Conversations) AS nvarchar(10)) AS Value UNION ALL SELECT CAST((SELECT COUNT(*) FROM ChatMessages) AS nvarchar(10)) UNION ALL SELECT CAST((SELECT COUNT(*) FROM MessageSources) AS nvarchar(10))"));

        // The new tables work on the upgraded database, and their rows reference the existing knowledge base and user.
        var conversation = Conversation.Create(kbId, _userId, Now);
        var answer = ChatMessage.CreateAssistantComplete(conversation.Id, "25 days [1].", "en", false, "answer-v2", [MessageSource.Create(1, docId, versionId, 0, null, null, 0.6f)], Now);
        db.Conversations.Add(conversation);
        db.ChatMessages.Add(answer);
        await db.SaveChangesAsync();
        Assert.Equal(1, await db.MessageSources.CountAsync(s => s.DocumentId == docId && s.VersionId == versionId));
    }
}
