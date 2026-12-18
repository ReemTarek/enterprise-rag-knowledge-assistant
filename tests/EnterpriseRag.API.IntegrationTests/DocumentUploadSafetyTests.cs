using System.Net;
using System.Net.Http.Headers;
using System.Text;
using EnterpriseRag.API.Http;
using EnterpriseRag.API.IntegrationTests.Support;
using Microsoft.EntityFrameworkCore;
using static EnterpriseRag.API.IntegrationTests.Support.DocumentApi;
using static EnterpriseRag.API.IntegrationTests.Support.KnowledgeBaseApi;

namespace EnterpriseRag.API.IntegrationTests;

/// <summary>Hostile and broken uploads: wrong status code, or any leftover object, is a failure.</summary>
[Collection(ApiDatabaseCollection.Name)]
public sealed class DocumentUploadSafetyTests(ApiDatabaseFixture db) : IAsyncLifetime
{
    private const long MaxFile = 26_214_400;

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

    private async Task<(Guid Kb, string Token)> EditorAsync()
    {
        var (kb, _, editor, _) = await CreateKbWithMembersAsync(_factory, _client);
        return (kb, editor.Token);
    }

    private async Task AssertRejectedAsync(HttpResponseMessage response, HttpStatusCode status, string problemType, string? code, Guid kb, string token)
    {
        Assert.Equal(status, response.StatusCode);
        var problem = await ProblemAsync(response);
        Assert.Equal(problemType, problem.GetProperty("type").GetString());
        if (code is not null)
        {
            Assert.Equal(code, problem.GetProperty("code").GetString());
        }

        Assert.Equal(0, FileCount(_factory));
        var live = await JsonAsync(await SendAsync(_client, HttpMethod.Get, DocsUrl(kb), token));
        // A rejected FIRST upload leaves an empty Failed document row (ledger, Task 3 deferred b); nothing may be Uploaded.
        Assert.All(live.GetProperty("items").EnumerateArray(), item => Assert.Equal("Failed", item.GetProperty("status").GetString()));
    }

    [Fact]
    public async Task ClientContentType_IsIgnored_StoredTypeComesFromTheDetectedContent()
    {
        var (kb, token) = await EditorAsync();

        var response = await UploadAsync(_client, token, kb, Txt(), "notes.txt", partContentType: "application/pdf");

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        var version = (await JsonAsync(response)).GetProperty("currentVersion");
        Assert.Equal("text/plain; charset=utf-8", version.GetProperty("contentType").GetString());
    }

    [Fact]
    public async Task ExecutableRenamedToPdf_Is415ContentMismatch_AndLeavesNothing()
    {
        var (kb, _, editor, _) = await CreateKbWithMembersAsync(_factory, _client);
        var exe = new byte[2048];
        exe[0] = (byte)'M';
        exe[1] = (byte)'Z';
        new Random(1).NextBytes(exe.AsSpan(2));

        var response = await UploadAsync(_client, editor.Token, kb, exe, "invoice.pdf", partContentType: "application/pdf");

        await AssertRejectedAsync(response, HttpStatusCode.UnsupportedMediaType, ProblemTypes.UnsupportedMediaType, "content_mismatch", kb, editor.Token);
    }

    [Fact]
    public async Task HtmlWithNulRenamedToTxt_IsRejected_AndLeavesNothing()
    {
        var (kb, _, editor, _) = await CreateKbWithMembersAsync(_factory, _client);
        var bytes = Encoding.UTF8.GetBytes("<html><script>alert(1)</script>\0</html>");

        var response = await UploadAsync(_client, editor.Token, kb, bytes, "page.txt", partContentType: "text/plain");

        Assert.True(response.StatusCode is HttpStatusCode.UnsupportedMediaType or HttpStatusCode.UnprocessableEntity,
            $"unexpected {(int)response.StatusCode}");
        Assert.Equal(0, FileCount(_factory));
    }

    [Fact]
    public async Task HtmlAsPlainTextWithoutNul_IsStoredAsTextPlain_AndServedAsHarmlessAttachment()
    {
        var (kb, owner, _, _) = await CreateKbWithMembersAsync(_factory, _client);
        var html = Encoding.UTF8.GetBytes("<html><script>alert(document.cookie)</script></html> " + Guid.NewGuid());
        var doc = await UploadOkAsync(_client, owner.Token, kb, html, "page.txt");

        var download = await SendAsync(_client, HttpMethod.Get, ContentUrl(kb, doc.Id, doc.VersionId), owner.Token);

        Assert.Equal("text/plain", download.Content.Headers.ContentType!.MediaType);
        Assert.Equal("nosniff", Assert.Single(download.Headers.GetValues("X-Content-Type-Options")));
        Assert.StartsWith("attachment;", Assert.Single(download.Content.Headers.GetValues("Content-Disposition")));
    }

    [Theory]
    [InlineData("malware.exe")]
    [InlineData("page.html")]
    [InlineData("archive.zip")]
    [InlineData("noextension")]
    [InlineData("report.pdf.exe")]
    public async Task DisallowedExtension_Is415UnsupportedType(string fileName)
    {
        var (kb, _, editor, _) = await CreateKbWithMembersAsync(_factory, _client);

        var response = await UploadAsync(_client, editor.Token, kb, Pdf(), fileName);

        await AssertRejectedAsync(response, HttpStatusCode.UnsupportedMediaType, ProblemTypes.UnsupportedMediaType, "unsupported_type", kb, editor.Token);
    }

    [Fact]
    public async Task ZeroByteFile_Is422Empty()
    {
        var (kb, _, editor, _) = await CreateKbWithMembersAsync(_factory, _client);

        var response = await UploadAsync(_client, editor.Token, kb, [], "empty.txt");

        await AssertRejectedAsync(response, HttpStatusCode.UnprocessableEntity, ProblemTypes.FileRejected, "empty", kb, editor.Token);
    }

    [Fact]
    public async Task OversizeFile_Is413_AndStorageIsLeftEmpty()
    {
        var (kb, _, editor, _) = await CreateKbWithMembersAsync(_factory, _client);
        await using var stream = new RepeatingTextStream(MaxFile + 1024 * 1024); // 26 MiB + 1 MiB, no Content-Length

        var response = await SendContentAsync(_client, HttpMethod.Post, DocsUrl(kb), editor.Token, StreamingMultipart(stream, "big.txt"));

        await AssertRejectedAsync(response, HttpStatusCode.RequestEntityTooLarge, ProblemTypes.PayloadTooLarge, "too_large", kb, editor.Token);
        // Reading stopped soon after the cap: the whole oversize body was not consumed.
        Assert.True(stream.Produced < MaxFile + 4 * 1024 * 1024, $"read {stream.Produced} bytes");
    }

    [Fact]
    public async Task FileExactlyAtTheCap_IsAccepted()
    {
        var (kb, token) = await EditorAsync();
        await using var stream = new RepeatingTextStream(MaxFile);

        var response = await SendContentAsync(_client, HttpMethod.Post, DocsUrl(kb), token, StreamingMultipart(stream, "max.txt"));

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(MaxFile, (await JsonAsync(response)).GetProperty("currentVersion").GetProperty("sizeBytes").GetInt64());
    }

    [Fact]
    public async Task PathTraversalFileName_IsStoredAsSanitizedDisplayName_AndKeysAreUnaffected()
    {
        var (kb, token) = await EditorAsync();

        var doc = await UploadOkAsync(_client, token, kb, Txt(), "../../etc/passwd.txt");

        var name = doc.Body.GetProperty("currentVersion").GetProperty("originalFileName").GetString()!;
        Assert.Equal("passwd.txt", name);
        var files = Directory.EnumerateFiles(_factory.StorageRoot, "*", SearchOption.AllDirectories).ToList();
        var file = Assert.Single(files);
        Assert.StartsWith(Path.GetFullPath(_factory.StorageRoot), Path.GetFullPath(file));
        Assert.DoesNotContain("passwd", file, StringComparison.OrdinalIgnoreCase);

        var windowsStyle = await UploadOkAsync(_client, token, kb, Txt(), @"..\..\windows\system32\evil.txt");
        Assert.Equal("evil.txt", windowsStyle.Body.GetProperty("currentVersion").GetProperty("originalFileName").GetString());
    }

    [Fact]
    public async Task RtlOverrideFileName_IsNeutralised()
    {
        var (kb, token) = await EditorAsync();

        var doc = await UploadOkAsync(_client, token, kb, Txt(), "invoice\u202Etxt.exe.txt");

        var name = doc.Body.GetProperty("currentVersion").GetProperty("originalFileName").GetString()!;
        Assert.DoesNotContain('\u202E', name);
        Assert.DoesNotContain('\u202E', doc.Body.GetProperty("title").GetString()!);
    }

    [Fact]
    public async Task Duplicate_Is409WithExistingDocumentId_AndLeavesNoSecondObject()
    {
        var (kb, token) = await EditorAsync();
        var bytes = Txt();
        var first = await UploadOkAsync(_client, token, kb, bytes, "one.txt");

        var second = await UploadAsync(_client, token, kb, bytes, "two.txt");

        Assert.Equal(HttpStatusCode.Conflict, second.StatusCode);
        var problem = await ProblemAsync(second);
        Assert.Equal(ProblemTypes.Conflict, problem.GetProperty("type").GetString());
        Assert.Equal(first.Id, problem.GetProperty("existingDocumentId").GetGuid());
        Assert.Equal(1, FileCount(_factory));
    }

    [Fact]
    public async Task SameContent_InADifferentKnowledgeBase_IsAllowed()
    {
        var (kb, token) = await EditorAsync();
        var (kb2, _, editor2, _) = await CreateKbWithMembersAsync(_factory, _client);
        var bytes = Txt();
        await UploadOkAsync(_client, token, kb, bytes, "one.txt");

        var other = await UploadAsync(_client, editor2.Token, kb2, bytes, "one.txt");

        Assert.Equal(HttpStatusCode.Created, other.StatusCode);
    }

    [Fact]
    public async Task ConcurrentIdenticalUploads_ExactlyOneSucceeds()
    {
        var (kb, token) = await EditorAsync();
        var bytes = Txt("concurrent " + Guid.NewGuid());

        var responses = await Task.WhenAll(Enumerable.Range(0, 4).Select(i => UploadAsync(_client, token, kb, bytes, $"c{i}.txt")));

        Assert.Equal(1, responses.Count(r => r.StatusCode == HttpStatusCode.Created));
        Assert.Equal(3, responses.Count(r => r.StatusCode == HttpStatusCode.Conflict));
        Assert.Equal(1, FileCount(_factory));
        var count = await ApiDatabaseFixture.WithDbAsync(_factory, context =>
            context.Documents.CountAsync(d => d.KnowledgeBaseId == kb));
        Assert.True(count >= 1);
    }

    [Fact]
    public async Task NotMultipart_Is415_AndMissingFilePart_Is400()
    {
        var (kb, token) = await EditorAsync();

        var json = await SendContentAsync(_client, HttpMethod.Post, DocsUrl(kb), token,
            System.Net.Http.Json.JsonContent.Create(new { file = "x" }));
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, json.StatusCode);
        Assert.Equal(ProblemTypes.UnsupportedMediaType, (await ProblemAsync(json)).GetProperty("type").GetString());

        var noFile = new MultipartFormDataContent { { new StringContent("only a title"), "title" } };
        var response = await SendContentAsync(_client, HttpMethod.Post, DocsUrl(kb), token, noFile);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);

        var wrongField = await SendContentAsync(_client, HttpMethod.Post, DocsUrl(kb), token,
            Multipart(Txt(), "a.txt", fieldName: "attachment"));
        Assert.Equal(HttpStatusCode.BadRequest, wrongField.StatusCode);
        Assert.Equal(0, FileCount(_factory));
    }

    [Fact]
    public async Task MalformedMultipartBody_Is400_NotA500()
    {
        var (kb, token) = await EditorAsync();
        var broken = new ByteArrayContent(Encoding.ASCII.GetBytes("--B\r\nContent-Disposition: form-data; name=\"file\"; filename=\"a.txt\"\r\n\r\nhello without end"));
        broken.Headers.ContentType = MediaTypeHeaderValue.Parse("multipart/form-data; boundary=B");

        var response = await SendContentAsync(_client, HttpMethod.Post, DocsUrl(kb), token, broken);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, FileCount(_factory));
    }

    [Fact]
    public async Task OverlongTitle_Is400()
    {
        var (kb, token) = await EditorAsync();

        var response = await UploadAsync(_client, token, kb, Txt(), "a.txt", title: new string('t', 5000));

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal(0, FileCount(_factory));
    }

    [Fact]
    public async Task ConnectionLostMidUpload_LeavesNoObject_AndNoUploadedVersion()
    {
        var (kb, owner, editor, _) = await CreateKbWithMembersAsync(_factory, _client);
        await using var stream = new RepeatingTextStream(10 * 1024 * 1024, failAfter: 2 * 1024 * 1024);

        try
        {
            using var response = await SendContentAsync(_client, HttpMethod.Post, DocsUrl(kb), editor.Token, StreamingMultipart(stream, "lost.txt"));
            Assert.NotEqual(HttpStatusCode.Created, response.StatusCode);
        }
        catch (Exception ex) when (ex is IOException or HttpRequestException or OperationCanceledException)
        {
            // The client side failed as well; what matters is the server state below.
        }

        // The server notices the broken body asynchronously: wait for compensation to finish.
        for (var i = 0; i < 50 && FileCount(_factory) > 0; i++)
        {
            await Task.Delay(100);
        }

        Assert.Equal(0, FileCount(_factory));
        var list = await JsonAsync(await SendAsync(_client, HttpMethod.Get, DocsUrl(kb), owner.Token));
        foreach (var item in list.GetProperty("items").EnumerateArray())
        {
            Assert.NotEqual("Uploaded", item.GetProperty("status").GetString());
        }
    }

    [Fact]
    public async Task CancelledRequest_LeavesNoObject()
    {
        var (kb, owner, editor, _) = await CreateKbWithMembersAsync(_factory, _client);
        using var cts = new CancellationTokenSource();
        await using var stream = new CancellingStream(10 * 1024 * 1024, 1024 * 1024, cts);

        try
        {
            using var response = await SendContentAsync(_client, HttpMethod.Post, DocsUrl(kb), editor.Token,
                StreamingMultipart(stream, "cancelled.txt"), ct: cts.Token);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or HttpRequestException)
        {
        }

        for (var i = 0; i < 50 && FileCount(_factory) > 0; i++)
        {
            await Task.Delay(100);
        }

        Assert.Equal(0, FileCount(_factory));
        var list = await JsonAsync(await SendAsync(_client, HttpMethod.Get, DocsUrl(kb), owner.Token));
        foreach (var item in list.GetProperty("items").EnumerateArray())
        {
            Assert.NotEqual("Uploaded", item.GetProperty("status").GetString());
        }
    }

    [Fact]
    public async Task LargeUpload_DoesNotBufferTheWholeFile()
    {
        var (kb, token) = await EditorAsync();
        const long size = 20 * 1024 * 1024;
        // Warm up (JIT, EF model, routing) so the measurement sees steady-state allocations only.
        await UploadOkAsync(_client, token, kb, Txt(), "warmup.txt");

        // The in-memory test transport itself allocates about 3.5x the body (client content copy + server pipe); measure that
        // baseline with an endpoint that merely drains the body and compare, so only the API pipeline is judged.
        await _client.PostAsync("/test/sink", new StringContent("warm"));
        await using var baselineStream = new RepeatingTextStream(size);
        var baselineStart = GC.GetTotalAllocatedBytes(precise: true);
        (await _client.PostAsync("/test/sink", StreamingMultipart(baselineStream, "large.txt"))).EnsureSuccessStatusCode();
        var baseline = GC.GetTotalAllocatedBytes(precise: true) - baselineStart;

        await using var stream = new RepeatingTextStream(size);
        var before = GC.GetTotalAllocatedBytes(precise: true);
        var response = await SendContentAsync(_client, HttpMethod.Post, DocsUrl(kb), token, StreamingMultipart(stream, "large.txt"));
        var allocated = GC.GetTotalAllocatedBytes(precise: true) - before;

        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        Assert.Equal(size, (await JsonAsync(response)).GetProperty("currentVersion").GetProperty("sizeBytes").GetInt64());
        var overhead = allocated - baseline;
        Assert.True(overhead < 8L * 1024 * 1024,
            $"the API pipeline allocated {overhead:N0} bytes more than a plain body drain for a {size:N0} byte upload");
    }

    [Fact]
    public async Task Replace_WithSpoofedContent_Is415_AndKeepsTheCurrentVersion()
    {
        var (kb, token) = await EditorAsync();
        var doc = await UploadOkAsync(_client, token, kb, Pdf(), "a.pdf");
        var filesBefore = FileCount(_factory);

        var response = await ReplaceAsync(_client, token, kb, doc.Id, Encoding.ASCII.GetBytes("MZ not a pdf at all"), "b.pdf");

        Assert.Equal(HttpStatusCode.UnsupportedMediaType, response.StatusCode);
        Assert.Equal(filesBefore, FileCount(_factory));
        var get = await JsonAsync(await SendAsync(_client, HttpMethod.Get, DocUrl(kb, doc.Id), token));
        Assert.Equal(doc.VersionId, get.GetProperty("currentVersionId").GetGuid());
        Assert.Equal("Uploaded", get.GetProperty("status").GetString());
    }

    /// <summary>Cancels the request after <paramref name="cancelAfter"/> bytes have been read.</summary>
    private sealed class CancellingStream(long length, long cancelAfter, CancellationTokenSource cts) : Stream
    {
        private readonly RepeatingTextStream _inner = new(length);

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _inner.Position; set => throw new NotSupportedException(); }

        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));

        public override int Read(Span<byte> buffer)
        {
            if (_inner.Produced >= cancelAfter)
            {
                cts.Cancel();
            }

            return _inner.Read(buffer);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(Read(buffer.Span));
        }

        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
