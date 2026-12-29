using EnterpriseRag.Infrastructure.Persistence;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseRag.Infrastructure.Tests.Persistence;

/// <summary>
/// Upgrading a database that already holds data (the state of <c>main</c>, up to <c>AddDocuments</c>) across the three Phase 4 migrations
/// (<c>WidenActiveHashIndex</c>, <c>AddIndexConfigurationAndChunks</c>, <c>AddIndexingState</c>). Every other persistence test
/// migrates an empty database from scratch.
/// </summary>
[Collection(SqlServerCollection.Name)]
public sealed class MigrationUpgradeTests(SqlServerFixture fixture)
{
    private const string LastMigrationOfMain = "20261216172245_AddDocuments";
    private static readonly DateTime Now = new(2026, 7, 8, 9, 10, 11, DateTimeKind.Utc);
    private static readonly string HashA = new('a', 64);
    private static readonly string HashB = new('b', 64);

    private static readonly Guid UserId = Guid.CreateVersion7();
    private static readonly Guid KbId = Guid.CreateVersion7();

    private static ServiceProvider NewProvider(string connectionString) =>
        InfrastructureHarness.Build(connectionString, new FakeDateTimeProvider(Now));

    private static async Task MigrateToAsync(AppDbContext db, string? target) =>
        await db.GetService<IMigrator>().MigrateAsync(target);

    private static async Task InsertKnowledgeBaseAndUserAsync(AppDbContext db)
    {
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO Users (Id, Email, DisplayName, PasswordHash, GlobalRole, IsActive, MustChangePassword, FailedLoginCount, CreatedAt, IsDeleted)
            VALUES ({UserId}, 'owner@example.com', 'Owner', 'hash', 'User', 1, 0, 0, {Now}, 0)
            """);
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO KnowledgeBases (Id, Name, PermissionVersion, CreatedAt, IsDeleted)
            VALUES ({KbId}, 'Legacy KB', 1, {Now}, 0)
            """);
    }

    private static async Task InsertDocumentAsync(AppDbContext db, Guid documentId, string title, Guid? currentVersionId, bool isDeleted = false) =>
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO Documents (Id, KnowledgeBaseId, Title, CurrentVersionId, NextVersionNumber, CreatedAt, IsDeleted, DeletedAt)
            VALUES ({documentId}, {KbId}, {title}, {currentVersionId}, 3, {Now}, {isDeleted}, {(isDeleted ? Now : (DateTime?)null)})
            """);

    private static async Task InsertVersionAsync(AppDbContext db, Guid versionId, Guid documentId, int number, string? hash, int status, string? errorCode = null) =>
        await db.Database.ExecuteSqlAsync($"""
            INSERT INTO DocumentVersions (Id, DocumentId, KnowledgeBaseId, VersionNumber, OriginalFileName, FileType, ContentType, StorageKey, Sha256, SizeBytes, Status, ErrorCode, CreatedAt)
            VALUES ({versionId}, {documentId}, {KbId}, {number}, 'file.txt', 1, 'text/plain; charset=utf-8', {"kb/doc/" + versionId}, {hash}, 10, {status}, {errorCode}, {Now})
            """);

    private static async Task<List<string>> RowsAsync(AppDbContext db, string sql) =>
        await db.Database.SqlQueryRaw<string>(sql).ToListAsync();

    [Fact]
    public async Task Upgrade_KeepsExistingKnowledgeBaseDocumentsAndVersions_AndLeavesNoPendingModelChanges()
    {
        await using var sp = NewProvider(fixture.NewDatabaseConnectionString());
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await MigrateToAsync(db, LastMigrationOfMain);

        var (doc1, doc1v1, doc1v2) = (Guid.CreateVersion7(), Guid.CreateVersion7(), Guid.CreateVersion7());
        var (doc2, doc2v1) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        var (doc3, doc3v1) = (Guid.CreateVersion7(), Guid.CreateVersion7());
        await InsertKnowledgeBaseAndUserAsync(db);
        await InsertDocumentAsync(db, doc1, "Policy", doc1v2);
        await InsertVersionAsync(db, doc1v1, doc1, 1, HashA, status: 2);                              // Uploaded
        await InsertVersionAsync(db, doc1v2, doc1, 2, HashA, status: 5, errorCode: "extraction_failed"); // Failed, same content hash: tolerated
        await InsertDocumentAsync(db, doc2, "Deleted copy", null, isDeleted: true);
        await InsertVersionAsync(db, doc2v1, doc2, 1, HashB, status: 7);                              // Deleted
        await InsertDocumentAsync(db, doc3, "Reuses the hash of a deleted one", doc3v1);
        await InsertVersionAsync(db, doc3v1, doc3, 1, HashB, status: 2);                              // Uploaded, same hash as a Deleted version
        await InsertVersionAsync(db, Guid.CreateVersion7(), doc3, 2, null, status: 1);                // Uploading, no hash yet

        await MigrateToAsync(db, null); // to the latest migration

        Assert.False(db.Database.HasPendingModelChanges());
        Assert.Equal([db.Database.GetMigrations().Last()], await RowsAsync(db, "SELECT TOP 1 MigrationId AS Value FROM __EFMigrationsHistory ORDER BY MigrationId DESC"));
        Assert.Equal(["Legacy KB"], await RowsAsync(db, "SELECT Name AS Value FROM KnowledgeBases"));
        Assert.Equal(["owner@example.com"], await RowsAsync(db, "SELECT Email AS Value FROM Users"));
        Assert.Equal(
            ["Deleted copy/0", "Policy/0", "Reuses the hash of a deleted one/0"],
            await RowsAsync(db, "SELECT CONCAT(Title, '/', CAST(IIF(IndexedVersionId IS NULL, 0, 1) AS int)) AS Value FROM Documents ORDER BY Title" /* IndexedVersionId is new and null */));
        // id | version | hash | status | ProcessingAttempts (the new column defaults to 0)
        string[] expected =
        [
            $"{doc1v1}|1|{HashA}|2|0",
            $"{doc1v2}|2|{HashA}|5|0",
            $"{doc2v1}|1|{HashB}|7|0",
            $"{doc3v1}|1|{HashB}|2|0",
        ];
        var actual = await RowsAsync(db, "SELECT CONCAT(Id, '|', VersionNumber, '|', Sha256, '|', Status, '|', ProcessingAttempts) AS Value FROM DocumentVersions WHERE Sha256 IS NOT NULL");
        Assert.Equal(expected.Select(e => e.ToLowerInvariant()).Order(), actual.Select(a => a.ToLowerInvariant()).Order());
        Assert.Equal([doc1v2.ToString()], (await RowsAsync(db, $"SELECT CAST(CurrentVersionId AS nvarchar(36)) AS Value FROM Documents WHERE Id = '{doc1}'")).Select(s => s.ToLowerInvariant()));
        Assert.Equal(["1"], await RowsAsync(db, "SELECT CAST(COUNT(*) AS nvarchar(10)) AS Value FROM DocumentVersions WHERE Sha256 IS NULL"));
    }

    [Fact]
    public async Task Upgrade_WidenedIndex_NowCoversProcessingAndIndexed_AndStillToleratesFailedAndDeletedDuplicates()
    {
        await using var sp = NewProvider(fixture.NewDatabaseConnectionString());
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await MigrateToAsync(db, LastMigrationOfMain);
        var doc = Guid.CreateVersion7();
        await InsertKnowledgeBaseAndUserAsync(db);
        await InsertDocumentAsync(db, doc, "Policy", null);
        await InsertVersionAsync(db, Guid.CreateVersion7(), doc, 1, HashA, status: 2);
        await MigrateToAsync(db, null);

        // Tolerated: Failed and Deleted versions of the same content.
        await InsertVersionAsync(db, Guid.CreateVersion7(), doc, 2, HashA, status: 5);
        await InsertVersionAsync(db, Guid.CreateVersion7(), doc, 3, HashA, status: 7);
        // Rejected: a second version of the same content in an active status (Processing, Indexed) in the same knowledge base.
        var processing = await Assert.ThrowsAsync<SqlException>(() => InsertVersionAsync(db, Guid.CreateVersion7(), doc, 4, HashA, status: 3));
        var indexed = await Assert.ThrowsAsync<SqlException>(() => InsertVersionAsync(db, Guid.CreateVersion7(), doc, 5, HashA, status: 4));
        Assert.All([processing, indexed], e => Assert.Contains("IX_DocumentVersions_KnowledgeBaseId_Sha256", e.Message));
    }

    [Fact]
    public async Task Upgrade_OfDataThatTheOldIndexAllowedButTheWidenedOneForbids_FailsLoudly_AndSuchDataCannotComeFromMain()
    {
        // The old filter covered only Uploaded. Two versions of one content in Processing/Indexed would have passed it, but main's
        // code never moves a version to Processing or Indexed (the Worker arrives with Phase 4) and its upload check already refused
        // duplicates in those statuses, so this state is unreachable from a real main database. If someone forces it anyway, the
        // migration must stop with the unique-index error rather than lose or silently alter rows.
        await using var sp = NewProvider(fixture.NewDatabaseConnectionString());
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await MigrateToAsync(db, LastMigrationOfMain);
        var doc = Guid.CreateVersion7();
        await InsertKnowledgeBaseAndUserAsync(db);
        await InsertDocumentAsync(db, doc, "Forced", null);
        await InsertVersionAsync(db, Guid.CreateVersion7(), doc, 1, HashA, status: 3);
        await InsertVersionAsync(db, Guid.CreateVersion7(), doc, 2, HashA, status: 4);

        var failure = await Assert.ThrowsAnyAsync<Exception>(() => MigrateToAsync(db, null));

        Assert.Contains("IX_DocumentVersions_KnowledgeBaseId_Sha256", failure.ToString());
        Assert.Equal(["2"], await RowsAsync(db, "SELECT CAST(COUNT(*) AS nvarchar(10)) AS Value FROM DocumentVersions"));
    }
}
