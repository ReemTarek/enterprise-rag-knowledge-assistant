using System.Security.Cryptography;
using System.Text;
using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Documents;
using EnterpriseRag.Application.Security;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Domain.Identity;
using EnterpriseRag.Domain.KnowledgeBases;
using EnterpriseRag.Infrastructure.Persistence;
using EnterpriseRag.Infrastructure.Persistence.Configurations;
using EnterpriseRag.Shared.Options;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseRag.Infrastructure.Tests.Persistence;

[Collection(SqlServerCollection.Name)]
public sealed class DocumentPersistenceTests(SqlServerFixture fixture)
{
    private static readonly DateTime FixedNow = new(2026, 7, 8, 9, 10, 11, DateTimeKind.Utc);
    private static readonly string HashA = new('a', 64);
    private static readonly string HashB = new('b', 64);

    private readonly Guid _ownerId = Guid.CreateVersion7();

    private async Task<ServiceProvider> MigratedAsync(FakeDateTimeProvider? clock = null)
    {
        var sp = InfrastructureHarness.Build(
            fixture.NewDatabaseConnectionString(), clock ?? new FakeDateTimeProvider(FixedNow), currentUserId: _ownerId.ToString());
        await InfrastructureHarness.MigrateAsync(sp);
        return sp;
    }

    private static async Task InScopeAsync(IServiceProvider sp, Func<IAppDbContext, IAsyncQueryExecutor, Task> action)
    {
        await using var scope = sp.CreateAsyncScope();
        await action(scope.ServiceProvider.GetRequiredService<IAppDbContext>(), scope.ServiceProvider.GetRequiredService<IAsyncQueryExecutor>());
    }

    private async Task<KnowledgeBase> AddKnowledgeBaseAsync(IServiceProvider sp, string name = "Docs")
    {
        var kb = KnowledgeBase.Create(name, null, _ownerId);
        await InScopeAsync(sp, async (db, query) =>
        {
            if (!await query.AnyAsync(db.Users.Where(u => u.Id == _ownerId), CancellationToken.None))
            {
                var owner = User.Create("owner@example.com", "Owner", "hash", GlobalRole.User, mustChangePassword: false);
                owner.Id = _ownerId;
                db.Add(owner);
            }

            db.Add(kb);
            await db.SaveChangesAsync(CancellationToken.None);
        });
        return kb;
    }

    private static Document NewDocument(Guid kbId, string title, string? uploadedHash, out DocumentVersion version)
    {
        var doc = Document.Create(kbId, title, Guid.NewGuid());
        var versionId = Guid.CreateVersion7();
        version = doc.AddVersion(title + ".pdf", DetectedFileType.Pdf, StorageKeys.For(kbId, doc.Id, versionId), FixedNow);
        version.Id = versionId;
        if (uploadedHash is not null)
        {
            doc.MarkVersionUploading(versionId);
            doc.MarkVersionUploaded(versionId, uploadedHash, 42);
        }

        return doc;
    }

    private static async Task SaveNewAsync(IServiceProvider sp, Document document) =>
        await InScopeAsync(sp, async (db, _) =>
        {
            db.Add(document);
            await db.SaveChangesAsync(CancellationToken.None);
        });

    [Fact]
    public async Task Migration_AddDocuments_Applies_AndHasNoPendingModelChanges()
    {
        await using var sp = await MigratedAsync();
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();

        Assert.Empty(await db.Database.GetPendingMigrationsAsync());
        Assert.False(db.Database.HasPendingModelChanges());
        Assert.Contains(await db.Database.GetAppliedMigrationsAsync(), m => m.EndsWith("_AddDocuments", StringComparison.Ordinal));
        Assert.Single(typeof(AppDbContext).Assembly.GetTypes(), t => t.Name == "AddDocuments");
        Assert.False(await db.Documents.AnyAsync());

        var filter = await db.Database.SqlQueryRaw<string>(
                "SELECT filter_definition AS [Value] FROM sys.indexes WHERE name = {0} AND is_unique = 1",
                DocumentVersionConfiguration.ActiveHashIndexName)
            .SingleAsync();
        Assert.Equal("(([Status] IN ((2), (3), (4))) AND [Sha256] IS NOT NULL)", filter);
        Assert.Equal(1, await db.Database.SqlQueryRaw<int>(
            "SELECT COUNT(*) AS [Value] FROM sys.indexes WHERE name = 'IX_DocumentVersions_DocumentId_VersionNumber' AND is_unique = 1").SingleAsync());
    }

    [Fact]
    public async Task Document_RoundTrips_WithVersions_AndUtcKinds()
    {
        await using var sp = await MigratedAsync();
        var kb = await AddKnowledgeBaseAsync(sp);
        var doc = NewDocument(kb.Id, "Handbook", HashA, out var v1);
        await SaveNewAsync(sp, doc);

        // A new version added to the TRACKED aggregate (the replace flow) is inserted, not treated as an update.
        Guid v2Id = Guid.Empty;
        await InScopeAsync(sp, async (db, query) =>
        {
            var loaded = await query.FirstOrDefaultAsync(db.Documents.Where(d => d.Id == doc.Id), CancellationToken.None);
            v2Id = Guid.CreateVersion7();
            var v2 = loaded!.AddVersion("v2.docx", DetectedFileType.Docx, StorageKeys.For(kb.Id, doc.Id, v2Id), FixedNow);
            v2.Id = v2Id;
            loaded.MarkVersionUploading(v2Id);
            loaded.MarkVersionFailed(v2Id, "corrupt");
            await db.SaveChangesAsync(CancellationToken.None);
        });

        await InScopeAsync(sp, async (db, query) =>
        {
            var loaded = (await query.FirstOrDefaultAsync(db.Documents.Where(d => d.Id == doc.Id), CancellationToken.None))!;
            Assert.Equal(kb.Id, loaded.KnowledgeBaseId);
            Assert.Equal("Handbook", loaded.Title);
            Assert.Equal(v1.Id, loaded.CurrentVersionId);
            Assert.Equal(3, loaded.NextVersionNumber);
            Assert.NotEmpty(loaded.RowVersion);
            Assert.Equal(DateTimeKind.Utc, loaded.CreatedAt.Kind);
            Assert.Equal(FixedNow, loaded.CreatedAt);
            Assert.Equal(_ownerId.ToString(), loaded.CreatedBy);

            Assert.Equal(2, loaded.Versions.Count);
            var first = loaded.Versions.Single(v => v.VersionNumber == 1);
            Assert.Equal(v1.Id, first.Id);
            Assert.Equal(kb.Id, first.KnowledgeBaseId);
            Assert.Equal(doc.Id, first.DocumentId);
            Assert.Equal("Handbook.pdf", first.OriginalFileName);
            Assert.Equal(DetectedFileType.Pdf, first.FileType);
            Assert.Equal("application/pdf", first.ContentType);
            Assert.Equal(StorageKeys.For(kb.Id, doc.Id, v1.Id), first.StorageKey);
            Assert.Equal(HashA, first.Sha256);
            Assert.Equal(42, first.SizeBytes);
            Assert.Equal(DocumentVersionStatus.Uploaded, first.Status);
            Assert.Equal(DateTimeKind.Utc, first.CreatedAt.Kind);
            Assert.NotEmpty(first.RowVersion);

            var second = loaded.Versions.Single(v => v.VersionNumber == 2);
            Assert.Equal(v2Id, second.Id);
            Assert.Equal(DocumentVersionStatus.Failed, second.Status);
            Assert.Equal("corrupt", second.ErrorCode);
            Assert.Null(second.Sha256);
            Assert.Null(second.SizeBytes);
        });
    }

    [Fact]
    public async Task DuplicateHashInSameKb_SecondUploadedVersion_ThrowsConflict()
    {
        await using var sp = await MigratedAsync();
        var kb = await AddKnowledgeBaseAsync(sp);
        await SaveNewAsync(sp, NewDocument(kb.Id, "First", HashA, out _));

        await InScopeAsync(sp, async (db, unused) =>
        {
            db.Add(NewDocument(kb.Id, "Second", HashA, out _));
            var ex = await Assert.ThrowsAsync<ConflictException>(() => db.SaveChangesAsync(CancellationToken.None));
            Assert.Equal(AppDbContext.DuplicateDocumentContentMessage, ex.Message);
        });

        // Not Uploaded (e.g. Failed) or a different hash does not collide; a deleted document's versions leave the index.
        var failed = NewDocument(kb.Id, "Failed", null, out var pending);
        failed.MarkVersionUploading(pending.Id);
        failed.MarkVersionFailed(pending.Id, "duplicate");
        await SaveNewAsync(sp, failed);
        await SaveNewAsync(sp, NewDocument(kb.Id, "Other", HashB, out _));

        await InScopeAsync(sp, async (db, query) =>
        {
            var first = await query.FirstOrDefaultAsync(db.Documents.Where(d => d.Title == "First"), CancellationToken.None);
            first!.Delete(FixedNow);
            await db.SaveChangesAsync(CancellationToken.None);
        });
        await SaveNewAsync(sp, NewDocument(kb.Id, "Reupload", HashA, out _));
    }

    [Theory]
    [InlineData(3)]
    [InlineData(4)]
    public async Task ActiveHashIndex_RejectsSecondVersionWithSameHash_WhenExistingIsProcessingOrIndexed(int status)
    {
        await using var sp = await MigratedAsync();
        var kb = await AddKnowledgeBaseAsync(sp);
        await SaveNewAsync(sp, NewDocument(kb.Id, "First", HashA, out var first));
        await SetStatusAsync(sp, first.Id, status);

        await InScopeAsync(sp, async (db, unused) =>
        {
            db.Add(NewDocument(kb.Id, "Second", HashA, out _));
            var ex = await Assert.ThrowsAsync<ConflictException>(() => db.SaveChangesAsync(CancellationToken.None));
            Assert.Equal(AppDbContext.DuplicateDocumentContentMessage, ex.Message);
        });
    }

    [Theory]
    [InlineData(5)]
    [InlineData(6)]
    public async Task ActiveHashIndex_AllowsSameHash_WhenExistingIsFailedOrDeleting(int status)
    {
        await using var sp = await MigratedAsync();
        var kb = await AddKnowledgeBaseAsync(sp);
        await SaveNewAsync(sp, NewDocument(kb.Id, "First", HashA, out var first));
        await SetStatusAsync(sp, first.Id, status);

        await SaveNewAsync(sp, NewDocument(kb.Id, "Second", HashA, out _));
    }

    private static async Task SetStatusAsync(IServiceProvider sp, Guid versionId, int status)
    {
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, await db.Database.ExecuteSqlRawAsync(
            "UPDATE DocumentVersions SET Status = {0} WHERE Id = {1}", status, versionId));
    }

    [Fact]
    public async Task SameHashInDifferentKb_IsAllowed()
    {
        await using var sp = await MigratedAsync();
        var kbA = await AddKnowledgeBaseAsync(sp, "A");
        var kbB = await AddKnowledgeBaseAsync(sp, "B");

        await SaveNewAsync(sp, NewDocument(kbA.Id, "A", HashA, out _));
        await SaveNewAsync(sp, NewDocument(kbB.Id, "B", HashA, out _));

        await using var scope = sp.CreateAsyncScope();
        Assert.Equal(2, await scope.ServiceProvider.GetRequiredService<AppDbContext>().DocumentVersions.CountAsync(v => v.Sha256 == HashA));
    }

    [Fact]
    public async Task SoftDeletedDocument_ExcludedByDefault_ButVisibleInAllDocuments()
    {
        await using var sp = await MigratedAsync();
        var kb = await AddKnowledgeBaseAsync(sp);
        var live = NewDocument(kb.Id, "Live", HashA, out _);
        var gone = NewDocument(kb.Id, "Gone", HashB, out _);
        await SaveNewAsync(sp, live);
        await SaveNewAsync(sp, gone);
        await InScopeAsync(sp, async (db, query) =>
        {
            (await query.FirstOrDefaultAsync(db.Documents.Where(d => d.Id == gone.Id), CancellationToken.None))!.Delete(FixedNow);
            await db.SaveChangesAsync(CancellationToken.None);
        });

        await InScopeAsync(sp, async (db, query) =>
        {
            Assert.Equal([live.Id], await query.ToListAsync(db.Documents.Select(d => d.Id), CancellationToken.None));
            var all = await query.ToListAsync(db.AllDocuments, CancellationToken.None);
            Assert.Equal(2, all.Count);
            var deleted = all.Single(d => d.Id == gone.Id);
            Assert.True(deleted.IsDeleted);
            Assert.Equal(FixedNow, deleted.DeletedAt);
            Assert.Equal(DocumentVersionStatus.Deleting, Assert.Single(deleted.Versions).Status); // versions loaded too

            // Hard delete (purge) removes the version rows with the document.
            db.Remove(deleted);
            await db.SaveChangesAsync(CancellationToken.None);
        });

        await using var scope = sp.CreateAsyncScope();
        var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal(1, await context.Documents.IgnoreQueryFilters().CountAsync());
        Assert.Equal(1, await context.DocumentVersions.CountAsync());
    }

    [Fact]
    public async Task Rename_StaleRowVersion_Throws412Concurrency()
    {
        await using var sp = await MigratedAsync();
        var kb = await AddKnowledgeBaseAsync(sp);
        var doc = NewDocument(kb.Id, "Old", HashA, out _);
        await SaveNewAsync(sp, doc);
        var stale = doc.RowVersion.ToArray();

        await InScopeAsync(sp, async (db, query) =>
        {
            var loaded = await query.FirstOrDefaultAsync(db.Documents.Where(d => d.Id == doc.Id), CancellationToken.None);
            db.SetExpectedRowVersion(loaded!, stale);
            loaded!.Rename("Someone else");
            await db.SaveChangesAsync(CancellationToken.None);
        });

        await InScopeAsync(sp, async (db, query) =>
        {
            var loaded = await query.FirstOrDefaultAsync(db.Documents.Where(d => d.Id == doc.Id), CancellationToken.None);
            await Assert.ThrowsAsync<ConcurrencyConflictException>(async () =>
            {
                db.SetExpectedRowVersion(loaded!, stale);
                loaded!.Rename("Mine");
                await db.SaveChangesAsync(CancellationToken.None);
            });
        });

        // Changed between load and save (precondition matched at load time) is also a 412.
        await InScopeAsync(sp, async (db, query) =>
        {
            var loaded = await query.FirstOrDefaultAsync(db.Documents.Where(d => d.Id == doc.Id), CancellationToken.None);
            db.SetExpectedRowVersion(loaded!, loaded!.RowVersion.ToArray());
            await InScopeAsync(sp, async (other, otherQuery) =>
            {
                (await otherQuery.FirstOrDefaultAsync(other.Documents.Where(d => d.Id == doc.Id), CancellationToken.None))!.Rename("Racer");
                await other.SaveChangesAsync(CancellationToken.None);
            });
            loaded.Rename("Mine");
            await Assert.ThrowsAsync<ConcurrencyConflictException>(() => db.SaveChangesAsync(CancellationToken.None));
        });
    }

    // ---- The Application handlers against real SQL (in-memory storage) ----

    private sealed class MemoryStorage : IFileStorageService
    {
        public Dictionary<string, byte[]> Objects { get; } = [];

        public async Task SaveAsync(string key, Stream content, CancellationToken ct)
        {
            using var buffer = new MemoryStream();
            await content.CopyToAsync(buffer, ct);
            Objects[key] = buffer.ToArray();
        }

        public Task<Stream> OpenReadAsync(string key, CancellationToken ct) => Task.FromResult<Stream>(new MemoryStream(Objects[key]));

        public Task DeleteAsync(string key, CancellationToken ct)
        {
            Objects.Remove(key);
            return Task.CompletedTask;
        }

        public Task<bool> ExistsAsync(string key, CancellationToken ct) => Task.FromResult(Objects.ContainsKey(key));
    }

    private sealed class PdfInspector(MemoryStorage storage) : IFileInspector
    {
        public async Task<FileInspectionResult> InspectAndStoreAsync(
            Stream content, string declaredFileName, long maxBytes, string storageKey, CancellationToken ct)
        {
            await storage.SaveAsync(storageKey, content, ct);
            var bytes = storage.Objects[storageKey];
            return new FileInspectionResult(DetectedFileType.Pdf, Convert.ToHexStringLower(SHA256.HashData(bytes)), bytes.Length);
        }
    }

    private sealed class HookScanner : IFileScanner
    {
        public Func<Task>? OnScan { get; set; }

        public async Task ScanAsync(string storageKey, CancellationToken ct)
        {
            if (OnScan is { } hook)
            {
                OnScan = null;
                await hook();
            }
        }
    }

    private static UploadDocumentHandler UploadHandler(IServiceProvider scoped, MemoryStorage storage, IFileScanner scanner) =>
        new(scoped.GetRequiredService<IAppDbContext>(),
            scoped.GetRequiredService<IAsyncQueryExecutor>(),
            scoped.GetRequiredService<IAccessPolicy>(),
            scoped.GetRequiredService<ICurrentUserService>(),
            new PdfInspector(storage),
            scanner,
            storage,
            new StorageOptions { Local = { RootPath = "unused" } },
            scoped.GetRequiredService<IDateTimeProvider>(),
            scoped.GetRequiredService<IAuditLogger>());

    [Fact]
    public async Task Handlers_RunAgainstRealSql_UploadListDuplicateRaceAndPurge()
    {
        var clock = new FakeDateTimeProvider(FixedNow);
        await using var sp = await MigratedAsync(clock);
        var kb = await AddKnowledgeBaseAsync(sp);
        var storage = new MemoryStorage();
        var pdf = Encoding.ASCII.GetBytes("%PDF-1.7 same content");

        DocumentDto first;
        await using (var scope = sp.CreateAsyncScope())
        {
            first = await UploadHandler(scope.ServiceProvider, storage, new HookScanner())
                .HandleAsync(new UploadDocumentCommand(kb.Id, "first.pdf", new MemoryStream(pdf), null), CancellationToken.None);
        }

        Assert.Equal(DocumentVersionStatus.Uploaded, first.Status);

        // Fast path: the duplicate query translates and finds the first document.
        await using (var scope = sp.CreateAsyncScope())
        {
            var ex = await Assert.ThrowsAsync<DuplicateDocumentException>(() => UploadHandler(scope.ServiceProvider, storage, new HookScanner())
                .HandleAsync(new UploadDocumentCommand(kb.Id, "copy.pdf", new MemoryStream(pdf), null), CancellationToken.None));
            Assert.Equal(first.Id, ex.ExistingDocumentId);
        }

        // Race: another request commits the same new content after our duplicate check; the unique index rejects our
        // final save, the port clears its tracker, and the handler compensates on a fresh query.
        var racy = Encoding.ASCII.GetBytes("%PDF-1.7 racy content");
        DocumentDto? winner = null;
        var scanner = new HookScanner
        {
            OnScan = async () =>
            {
                await using var other = sp.CreateAsyncScope();
                winner = await UploadHandler(other.ServiceProvider, storage, new HookScanner())
                    .HandleAsync(new UploadDocumentCommand(kb.Id, "winner.pdf", new MemoryStream(racy), null), CancellationToken.None);
            },
        };
        await using (var scope = sp.CreateAsyncScope())
        {
            var ex = await Assert.ThrowsAsync<DuplicateDocumentException>(() => UploadHandler(scope.ServiceProvider, storage, scanner)
                .HandleAsync(new UploadDocumentCommand(kb.Id, "loser.pdf", new MemoryStream(racy), null), CancellationToken.None));
            Assert.Equal(winner!.Id, ex.ExistingDocumentId);
        }

        Assert.Equal(2, storage.Objects.Count); // first + winner; both losers' objects were compensated

        await using (var scope = sp.CreateAsyncScope())
        {
            var list = scope.ServiceProvider.GetRequiredService<ListDocumentsHandler>();
            var all = await list.HandleAsync(new ListDocumentsQuery(kb.Id, 1, 10, null, IncludeFailed: true), CancellationToken.None);
            Assert.Equal(4, all.TotalCount);
            var visible = await list.HandleAsync(new ListDocumentsQuery(kb.Id, 1, 10, null), CancellationToken.None);
            Assert.Equal(2, visible.TotalCount); // failed first uploads are hidden by default
            Assert.Equal(2, visible.FailedCount);
            var uploaded = await list.HandleAsync(new ListDocumentsQuery(kb.Id, 1, 10, DocumentVersionStatus.Uploaded), CancellationToken.None);
            Assert.Equal(new[] { first.Id, winner!.Id }.Order(), uploaded.Items.Select(d => d.Id).Order());
            var failed = await list.HandleAsync(new ListDocumentsQuery(kb.Id, 1, 10, DocumentVersionStatus.Failed, IncludeFailed: true), CancellationToken.None);
            Assert.Equal(2, failed.TotalCount);
            var details = scope.ServiceProvider.GetRequiredService<GetDocumentHandler>();
            foreach (var item in failed.Items)
            {
                Assert.Null(item.CurrentVersionId);
                var dto = await details.HandleAsync(new GetDocumentQuery(kb.Id, item.Id), CancellationToken.None);
                var version = Assert.Single(dto.Versions!);
                Assert.Equal(DocumentVersionStatus.Failed, version.Status);
                Assert.Equal("duplicate", version.ErrorCode);
            }
        }

        // Delete + purge after the grace window removes rows (the purge handler resolves only Application ports).
        await using (var scope = sp.CreateAsyncScope())
        {
            await scope.ServiceProvider.GetRequiredService<DeleteDocumentHandler>()
                .HandleAsync(new DeleteDocumentCommand(kb.Id, first.Id), CancellationToken.None);
        }

        clock.UtcNow = FixedNow.AddDays(1);
        await using (var scope = sp.CreateAsyncScope())
        {
            var purge = new PurgeDeletedDocumentsHandler(
                scope.ServiceProvider.GetRequiredService<IAppDbContext>(),
                scope.ServiceProvider.GetRequiredService<IAsyncQueryExecutor>(),
                storage,
                new EnterpriseRag.Application.Tests.Fakes.InMemoryVectorStore(),
                new StorageOptions { Local = { RootPath = "unused" } },
                clock,
                scope.ServiceProvider.GetRequiredService<IAuditLogger>());
            var result = await purge.HandleAsync(CancellationToken.None);
            Assert.Equal(new PurgeResult(1, 1, 0), result);
        }

        await using (var scope = sp.CreateAsyncScope())
        {
            var context = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.False(await context.Documents.IgnoreQueryFilters().AnyAsync(d => d.Id == first.Id));
            Assert.Equal(3, await context.Documents.CountAsync());
            Assert.Contains(await context.AuditLogs.Select(a => a.Action).ToListAsync(), a => a == AuditActions.DocumentPurged);
        }

        Assert.Single(storage.Objects); // only the winner's object remains
    }
}
