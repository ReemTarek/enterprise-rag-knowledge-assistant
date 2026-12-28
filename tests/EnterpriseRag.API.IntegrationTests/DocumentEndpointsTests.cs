using System.Net;
using System.Text.Json;
using EnterpriseRag.API.Http;
using EnterpriseRag.API.IntegrationTests.Support;
using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Documents;
using EnterpriseRag.Shared.Options;
using EnterpriseRag.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static EnterpriseRag.API.IntegrationTests.Support.DocumentApi;
using static EnterpriseRag.API.IntegrationTests.Support.KnowledgeBaseApi;

namespace EnterpriseRag.API.IntegrationTests;

/// <summary>Document endpoint behaviour against real SQL and a real (temp directory) object store.</summary>
[Collection(ApiDatabaseCollection.Name)]
public sealed class DocumentEndpointsTests(ApiDatabaseFixture db) : IAsyncLifetime
{
    private ApiFactory _factory = null!;
    private HttpClient _client = null!;

    public Task InitializeAsync()
    {
        _factory = db.CreateFactory();
        _client = AuthHttp.CreateClient(_factory);
        return Task.CompletedTask;
    }

    public async Task DisposeAsync()
    {
        _client.Dispose();
        await _factory.DisposeAsync();
    }

    [Fact]
    public async Task Upload_Returns201WithLocationAndETag_AndTheDocument()
    {
        var (kb, _, editor, _) = await CreateKbWithMembersAsync(_factory, _client);
        var bytes = Pdf();

        var response = await UploadAsync(_client, editor.Token, kb, bytes, "Quarterly Report.pdf");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var body = await JsonAsync(response);
        var id = body.GetProperty("id").GetGuid();
        Assert.EndsWith($"/api/knowledge-bases/{kb}/documents/{id}", response.Headers.Location!.OriginalString);
        Assert.Equal(Quote(body.GetProperty("rowVersion").GetString()!), response.Headers.ETag!.Tag);
        Assert.Equal("Quarterly Report", body.GetProperty("title").GetString());
        Assert.Equal("Uploaded", body.GetProperty("status").GetString());
        var version = body.GetProperty("currentVersion");
        Assert.Equal(1, version.GetProperty("versionNumber").GetInt32());
        Assert.Equal("application/pdf", version.GetProperty("contentType").GetString());
        Assert.Equal(bytes.Length, version.GetProperty("sizeBytes").GetInt64());
        Assert.Equal(64, version.GetProperty("sha256").GetString()!.Length);
        Assert.DoesNotContain("storageKey", body.GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, FileCount(_factory));
    }

    [Fact]
    public async Task Upload_WithTitleField_UsesIt()
    {
        var (kb, _, editor, _) = await CreateKbWithMembersAsync(_factory, _client);

        var doc = await UploadOkAsync(_client, editor.Token, kb, Txt(), "notes.txt", title: "My custom title");

        Assert.Equal("My custom title", doc.Body.GetProperty("title").GetString());
    }

    [Fact]
    public async Task UploadListGetDownload_RoundTrip_BytesEqual_WithSafeHeaders()
    {
        var (kb, owner, _, viewer) = await CreateKbWithMembersAsync(_factory, _client);
        var bytes = Docx();
        var doc = await UploadOkAsync(_client, owner.Token, kb, bytes, "Spec v1.docx");

        var list = await SendAsync(_client, HttpMethod.Get, $"{DocsUrl(kb)}?page=1&pageSize=10", viewer.Token);
        Assert.Equal(HttpStatusCode.OK, list.StatusCode);
        var listBody = await JsonAsync(list);
        Assert.Equal(1, listBody.GetProperty("totalCount").GetInt32());
        Assert.Equal(doc.Id, listBody.GetProperty("items")[0].GetProperty("id").GetGuid());

        var get = await SendAsync(_client, HttpMethod.Get, DocUrl(kb, doc.Id), viewer.Token);
        Assert.Equal(HttpStatusCode.OK, get.StatusCode);
        Assert.Equal(doc.ETag, get.Headers.ETag!.Tag);
        var getBody = await JsonAsync(get);
        Assert.Single(getBody.GetProperty("versions").EnumerateArray());

        var download = await SendAsync(_client, HttpMethod.Get, ContentUrl(kb, doc.Id, doc.VersionId), viewer.Token);
        Assert.Equal(HttpStatusCode.OK, download.StatusCode);
        Assert.Equal(bytes, await download.Content.ReadAsByteArrayAsync());
        Assert.Equal("application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            download.Content.Headers.ContentType!.MediaType);
        Assert.Equal(bytes.Length, download.Content.Headers.ContentLength);
        Assert.Equal("nosniff", Assert.Single(download.Headers.GetValues("X-Content-Type-Options")));
        Assert.Contains("no-store", download.Headers.CacheControl!.ToString());
        var disposition = Assert.Single(download.Content.Headers.GetValues("Content-Disposition"));
        Assert.StartsWith("attachment;", disposition);
        Assert.Contains("filename=\"Spec v1.docx\"", disposition);
        Assert.Contains("filename*=UTF-8''Spec%20v1.docx", disposition);
    }

    [Fact]
    public async Task Download_ArabicFileName_UsesRfc5987_AndRoundTripsTheName()
    {
        var (kb, owner, _, _) = await CreateKbWithMembersAsync(_factory, _client);
        var bytes = Txt("مرحبا بالعالم\n" + Guid.NewGuid());
        const string name = "تقرير المبيعات.txt";

        var doc = await UploadOkAsync(_client, owner.Token, kb, bytes, name);
        Assert.Equal(name, doc.Body.GetProperty("currentVersion").GetProperty("originalFileName").GetString());
        Assert.Equal("تقرير المبيعات", doc.Body.GetProperty("title").GetString());

        var download = await SendAsync(_client, HttpMethod.Get, ContentUrl(kb, doc.Id, doc.VersionId), owner.Token);
        var disposition = Assert.Single(download.Content.Headers.GetValues("Content-Disposition"));
        Assert.Contains("filename*=UTF-8''" + Uri.EscapeDataString(name), disposition);
        Assert.All(disposition, c => Assert.True(c < 128, "header must be ASCII"));
        Assert.Equal(bytes, await download.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Replace_CreatesVersion2_AndBothVersionsStayDownloadable()
    {
        var (kb, _, editor, viewer) = await CreateKbWithMembersAsync(_factory, _client);
        var v1 = Txt("first version " + Guid.NewGuid());
        var v2 = Txt("second version " + Guid.NewGuid());
        var doc = await UploadOkAsync(_client, editor.Token, kb, v1, "plan.txt");

        var replace = await ReplaceAsync(_client, editor.Token, kb, doc.Id, v2, "plan-final.txt");

        Assert.Equal(HttpStatusCode.Created, replace.StatusCode);
        Assert.EndsWith($"/api/knowledge-bases/{kb}/documents/{doc.Id}", replace.Headers.Location!.OriginalString);
        var body = await JsonAsync(replace);
        Assert.Equal(2, body.GetProperty("versionCount").GetInt32());
        var current = body.GetProperty("currentVersion");
        Assert.Equal(2, current.GetProperty("versionNumber").GetInt32());
        Assert.Equal("plan-final.txt", current.GetProperty("originalFileName").GetString());
        Assert.NotEqual(doc.ETag, replace.Headers.ETag!.Tag);

        var download1 = await SendAsync(_client, HttpMethod.Get, ContentUrl(kb, doc.Id, doc.VersionId), viewer.Token);
        Assert.Equal(v1, await download1.Content.ReadAsByteArrayAsync());
        var download2 = await SendAsync(_client, HttpMethod.Get, ContentUrl(kb, doc.Id, current.GetProperty("id").GetGuid()), viewer.Token);
        Assert.Equal(v2, await download2.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Replace_WithSameContentAsAnotherDocument_Is409()
    {
        var (kb, _, editor, _) = await CreateKbWithMembersAsync(_factory, _client);
        var shared = Txt("shared content " + Guid.NewGuid());
        var first = await UploadOkAsync(_client, editor.Token, kb, shared, "a.txt");
        var second = await UploadOkAsync(_client, editor.Token, kb, Txt(), "b.txt");

        var response = await ReplaceAsync(_client, editor.Token, kb, second.Id, shared, "b2.txt");

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal(first.Id, (await JsonAsync(response)).GetProperty("existingDocumentId").GetGuid());
    }

    [Fact]
    public async Task Rename_WithCurrentETag_Succeeds_AndReturnsNewETag()
    {
        var (kb, _, editor, _) = await CreateKbWithMembersAsync(_factory, _client);
        var doc = await UploadOkAsync(_client, editor.Token, kb, Txt(), "old.txt");

        var response = await RenameAsync(_client, editor.Token, kb, doc.Id, "New title", doc.ETag);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var body = await JsonAsync(response);
        Assert.Equal("New title", body.GetProperty("title").GetString());
        Assert.NotEqual(doc.ETag, response.Headers.ETag!.Tag);
        Assert.Equal(Quote(body.GetProperty("rowVersion").GetString()!), response.Headers.ETag!.Tag);
    }

    [Fact]
    public async Task Rename_WithStaleETag_Is412_AndTitleUnchanged()
    {
        var (kb, _, editor, _) = await CreateKbWithMembersAsync(_factory, _client);
        var doc = await UploadOkAsync(_client, editor.Token, kb, Txt(), "doc.txt");
        Assert.Equal(HttpStatusCode.OK, (await RenameAsync(_client, editor.Token, kb, doc.Id, "First rename", doc.ETag)).StatusCode);

        var stale = await RenameAsync(_client, editor.Token, kb, doc.Id, "Second rename", doc.ETag);

        Assert.Equal(HttpStatusCode.PreconditionFailed, stale.StatusCode);
        Assert.Equal(ProblemTypes.PreconditionFailed, (await ProblemAsync(stale)).GetProperty("type").GetString());
        var get = await JsonAsync(await SendAsync(_client, HttpMethod.Get, DocUrl(kb, doc.Id), editor.Token));
        Assert.Equal("First rename", get.GetProperty("title").GetString());
    }

    [Fact]
    public async Task Rename_WithoutIfMatch_Is428_AndWithInvalidIfMatch_Is400()
    {
        var (kb, _, editor, _) = await CreateKbWithMembersAsync(_factory, _client);
        var doc = await UploadOkAsync(_client, editor.Token, kb, Txt(), "doc.txt");

        var missing = await RenameAsync(_client, editor.Token, kb, doc.Id, "Title", ifMatch: null);
        Assert.Equal(HttpStatusCode.PreconditionRequired, missing.StatusCode);
        Assert.Equal(ProblemTypes.PreconditionRequired, (await ProblemAsync(missing)).GetProperty("type").GetString());

        foreach (var invalid in new[] { "*", "W/\"AAAA\"", "\"!!not-base64!!\"", "\"AAAA\", \"BBBB\"" })
        {
            var response = await RenameAsync(_client, editor.Token, kb, doc.Id, "Title", invalid);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
    }

    [Fact]
    public async Task Rename_WithInvalidTitle_Is400()
    {
        var (kb, _, editor, _) = await CreateKbWithMembersAsync(_factory, _client);
        var doc = await UploadOkAsync(_client, editor.Token, kb, Txt(), "doc.txt");

        var response = await RenameAsync(_client, editor.Token, kb, doc.Id, "   ", doc.ETag);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(ProblemTypes.Validation, (await ProblemAsync(response)).GetProperty("type").GetString());
    }

    [Fact]
    public async Task Delete_Returns204_ThenEverythingIs404_AndPurgeRemovesTheObject()
    {
        var (kb, owner, editor, _) = await CreateKbWithMembersAsync(_factory, _client);
        var doc = await UploadOkAsync(_client, editor.Token, kb, Txt(), "gone.txt");
        Assert.Equal(1, FileCount(_factory));

        var delete = await SendAsync(_client, HttpMethod.Delete, DocUrl(kb, doc.Id), editor.Token);
        Assert.Equal(HttpStatusCode.NoContent, delete.StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(_client, HttpMethod.Get, DocUrl(kb, doc.Id), owner.Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await SendAsync(_client, HttpMethod.Get, ContentUrl(kb, doc.Id, doc.VersionId), owner.Token)).StatusCode);
        var list = await JsonAsync(await SendAsync(_client, HttpMethod.Get, DocsUrl(kb), owner.Token));
        Assert.Equal(0, list.GetProperty("totalCount").GetInt32());
        Assert.Equal(1, FileCount(_factory)); // kept until the grace window has passed

        // Age the deletion past the grace window, then run the purge exactly as the worker does.
        await ApiDatabaseFixture.WithDbAsync(_factory, async context =>
        {
            await context.Database.ExecuteSqlAsync(
                $"UPDATE Documents SET DeletedAt = DATEADD(HOUR, -3, SYSUTCDATETIME()) WHERE Id = {doc.Id}");
            return 0;
        });
        await using var scope = _factory.Services.CreateAsyncScope();
        var sp = scope.ServiceProvider;
        // The API host has no vector store yet (Task 9); no index configuration exists here, so none is ever called.
        var purge = await new PurgeDeletedDocumentsHandler(
                sp.GetRequiredService<IAppDbContext>(), sp.GetRequiredService<IAsyncQueryExecutor>(), sp.GetRequiredService<IFileStorageService>(),
                new NoVectorStore(), sp.GetRequiredService<StorageOptions>(), sp.GetRequiredService<IDateTimeProvider>(), sp.GetRequiredService<IAuditLogger>())
            .HandleAsync(CancellationToken.None);

        Assert.Equal(1, purge.DocumentsPurged);
        Assert.Equal(0, FileCount(_factory));
    }

    [Fact]
    public async Task Deleted_ContentCanBeUploadedAgain()
    {
        var (kb, _, editor, _) = await CreateKbWithMembersAsync(_factory, _client);
        var bytes = Txt();
        var doc = await UploadOkAsync(_client, editor.Token, kb, bytes, "x.txt");
        await SendAsync(_client, HttpMethod.Delete, DocUrl(kb, doc.Id), editor.Token);

        var again = await UploadAsync(_client, editor.Token, kb, bytes, "x.txt");

        Assert.Equal(HttpStatusCode.Created, again.StatusCode);
    }

    [Fact]
    public async Task List_SupportsPagingAndStatusFilter_AndRejectsInvalidStatus()
    {
        var (kb, owner, editor, _) = await CreateKbWithMembersAsync(_factory, _client);
        for (var i = 0; i < 3; i++)
        {
            await UploadOkAsync(_client, editor.Token, kb, Txt(), $"f{i}.txt");
        }

        var page = await JsonAsync(await SendAsync(_client, HttpMethod.Get, $"{DocsUrl(kb)}?page=2&pageSize=2", owner.Token));
        Assert.Equal(3, page.GetProperty("totalCount").GetInt32());
        Assert.Single(page.GetProperty("items").EnumerateArray());

        var uploaded = await JsonAsync(await SendAsync(_client, HttpMethod.Get, $"{DocsUrl(kb)}?status=Uploaded", owner.Token));
        Assert.Equal(3, uploaded.GetProperty("totalCount").GetInt32());
        var indexed = await JsonAsync(await SendAsync(_client, HttpMethod.Get, $"{DocsUrl(kb)}?status=Indexed", owner.Token));
        Assert.Equal(0, indexed.GetProperty("totalCount").GetInt32());

        var withFailed = await JsonAsync(await SendAsync(_client, HttpMethod.Get, $"{DocsUrl(kb)}?includeFailed=true", owner.Token));
        Assert.Equal(3, withFailed.GetProperty("totalCount").GetInt32());
        Assert.Equal(0, withFailed.GetProperty("failedCount").GetInt32());

        foreach (var bad in new[] { "status=Bogus", "status=99" })
        {
            var response = await SendAsync(_client, HttpMethod.Get, $"{DocsUrl(kb)}?{bad}", owner.Token);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
    }

    [Fact]
    public async Task UploadDownloadDelete_AreAudited_WithoutFileNames()
    {
        var (kb, _, editor, viewer) = await CreateKbWithMembersAsync(_factory, _client);
        var doc = await UploadOkAsync(_client, editor.Token, kb, Txt(), "secret-name-for-audit.txt");
        await SendAsync(_client, HttpMethod.Get, ContentUrl(kb, doc.Id, doc.VersionId), viewer.Token);
        await SendAsync(_client, HttpMethod.Delete, DocUrl(kb, doc.Id), editor.Token);

        var entries = await ApiDatabaseFixture.WithDbAsync(_factory, context =>
            context.AuditLogs.AsNoTracking().Where(a => a.TargetId == doc.Id.ToString()).OrderBy(a => a.OccurredAt).ToListAsync());

        Assert.Contains(entries, a => a.Action == "document.uploaded" && a.ActorId == editor.Id.ToString());
        Assert.Contains(entries, a => a.Action == "document.downloaded" && a.ActorId == viewer.Id.ToString());
        Assert.Contains(entries, a => a.Action == "document.deleted" && a.ActorId == editor.Id.ToString());
        Assert.All(entries, a => Assert.DoesNotContain("secret-name-for-audit", a.DetailsJson ?? string.Empty));
    }

    [Fact]
    public async Task Upload_IsRateLimitedPerUser()
    {
        await using var limited = new ApiFactory(connectionString: db.ConnectionString,
            settings: new Dictionary<string, string?> { ["RateLimit:UploadPermitsPerMinute"] = "2" });
        using var client = AuthHttp.CreateClient(limited);
        var (kb, _, editor, _) = await CreateKbWithMembersAsync(limited, client);
        var other = await CreateUserAsync(limited, "solo");
        var (otherKb, _) = await CreateKbAsync(client, other.Token);

        Assert.Equal(HttpStatusCode.Created, (await UploadAsync(client, editor.Token, kb, Txt(), "1.txt")).StatusCode);
        Assert.Equal(HttpStatusCode.Created, (await UploadAsync(client, editor.Token, kb, Txt(), "2.txt")).StatusCode);
        var third = await UploadAsync(client, editor.Token, kb, Txt(), "3.txt");

        Assert.Equal(HttpStatusCode.TooManyRequests, third.StatusCode);
        Assert.NotNull(third.Headers.RetryAfter);
        Assert.Equal(ProblemTypes.TooManyRequests, (await ProblemAsync(third)).GetProperty("type").GetString());
        // Another user has their own bucket; a replace shares the uploader's bucket.
        Assert.Equal(HttpStatusCode.Created, (await UploadAsync(client, other.Token, otherKb, Txt(), "o.txt")).StatusCode);
    }

    private sealed class NoVectorStore : IVectorStore
    {
        public Task EnsureCollectionAsync(string collection, int dimensions, CancellationToken ct) => throw new NotSupportedException();
        public Task<VectorCollectionInfo?> GetCollectionAsync(string collection, CancellationToken ct) => throw new NotSupportedException();
        public Task UpsertAsync(string collection, IReadOnlyList<VectorPoint> points, CancellationToken ct) => throw new NotSupportedException();
        public Task<IReadOnlyList<VectorHit>> SearchAsync(string collection, float[] vector, VectorSearchFilter filter, int limit, float scoreThreshold, CancellationToken ct) => throw new NotSupportedException();
        public Task SetActiveAsync(string collection, Guid versionId, bool isActive, CancellationToken ct) => throw new NotSupportedException();
        public Task<long> CountByVersionAsync(string collection, Guid versionId, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteByVersionAsync(string collection, Guid versionId, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteByDocumentAsync(string collection, Guid documentId, CancellationToken ct) => throw new NotSupportedException();
        public Task DeleteCollectionAsync(string collection, CancellationToken ct) => throw new NotSupportedException();
    }
}
