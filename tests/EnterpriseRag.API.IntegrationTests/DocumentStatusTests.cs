using System.Text.Json;
using EnterpriseRag.API.IntegrationTests.Support;
using Microsoft.EntityFrameworkCore;
using static EnterpriseRag.API.IntegrationTests.Support.DocumentApi;
using static EnterpriseRag.API.IntegrationTests.Support.KnowledgeBaseApi;

namespace EnterpriseRag.API.IntegrationTests;

/// <summary>What members see of the Worker's progress: status, error code and warning code per document.</summary>
[Collection(ApiDatabaseCollection.Name)]
public sealed class DocumentStatusTests(ApiDatabaseFixture db) : IAsyncLifetime
{
    private static readonly DateTime Now = new(2026, 12, 28, 10, 0, 0, DateTimeKind.Utc);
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

    private Task MutateAsync(Guid documentId, Action<Domain.Documents.Document> change) =>
        ApiDatabaseFixture.WithDbAsync(_factory, async context =>
        {
            var document = await context.Documents.Include(d => d.Versions).SingleAsync(d => d.Id == documentId);
            change(document);
            await context.SaveChangesAsync();
            return 0;
        });

    private async Task<JsonElement> ListAsync(Guid kb, string token, string query = "")
    {
        var response = await SendAsync(_client, HttpMethod.Get, $"{DocsUrl(kb)}{query}", token);
        Assert.True(response.IsSuccessStatusCode);
        return await JsonAsync(response);
    }

    [Fact]
    public async Task List_ExposesStatusAndErrorCode_ForFailedNoTextDocument()
    {
        var (kb, owner, editor, viewer) = await CreateKbWithMembersAsync(_factory, _client);
        var noText = await UploadOkAsync(_client, editor.Token, kb, Pdf(), "scan.pdf");
        await MutateAsync(noText.Id, d =>
        {
            d.StartProcessing(noText.VersionId, Now);
            d.FailProcessing(noText.VersionId, "no_text", null);
        });

        // The document appears in the normal list (it is not an empty failed upload) with the reason code.
        foreach (var token in new[] { owner.Token, viewer.Token })
        {
            var list = await ListAsync(kb, token);
            var item = Assert.Single(list.GetProperty("items").EnumerateArray());
            Assert.Equal(noText.Id, item.GetProperty("id").GetGuid());
            Assert.Equal("Failed", item.GetProperty("status").GetString());
            Assert.Equal("no_text", item.GetProperty("errorCode").GetString());
            Assert.Equal(JsonValueKind.Null, item.GetProperty("warningCode").ValueKind);
            Assert.Equal(0, list.GetProperty("failedCount").GetInt32());
        }

        var detail = await JsonAsync(await SendAsync(_client, HttpMethod.Get, DocUrl(kb, noText.Id), owner.Token));
        Assert.Equal("Failed", detail.GetProperty("status").GetString());
        Assert.Equal("no_text", detail.GetProperty("errorCode").GetString());
        Assert.Equal("no_text", detail.GetProperty("versions")[0].GetProperty("errorCode").GetString());
        Assert.DoesNotContain("storageKey", detail.GetRawText(), StringComparison.OrdinalIgnoreCase);

        // A healthy document has no error code.
        var healthy = await UploadOkAsync(_client, editor.Token, kb, Txt(), "ok.txt");
        var all = await ListAsync(kb, owner.Token);
        var ok = all.GetProperty("items").EnumerateArray().Single(i => i.GetProperty("id").GetGuid() == healthy.Id);
        Assert.Equal("Uploaded", ok.GetProperty("status").GetString());
        Assert.Equal(JsonValueKind.Null, ok.GetProperty("errorCode").ValueKind);
    }

    [Fact]
    public async Task List_FilterStatusIndexed_ReturnsOnlyIndexed_AndExposesTheWarningCode()
    {
        var (kb, owner, editor, _) = await CreateKbWithMembersAsync(_factory, _client);
        var indexed = await UploadOkAsync(_client, editor.Token, kb, Txt(), "indexed.txt");
        var processing = await UploadOkAsync(_client, editor.Token, kb, Txt(), "processing.txt");
        var failed = await UploadOkAsync(_client, editor.Token, kb, Txt(), "failed.txt");
        await UploadOkAsync(_client, editor.Token, kb, Txt(), "uploaded.txt");
        var configId = Guid.NewGuid();
        await MutateAsync(indexed.Id, d =>
        {
            d.StartProcessing(indexed.VersionId, Now);
            d.MarkVersionIndexed(indexed.VersionId, configId, 3, "arabic_pdf_low_quality");
        });
        await MutateAsync(processing.Id, d => d.StartProcessing(processing.VersionId, Now));
        await MutateAsync(failed.Id, d =>
        {
            d.StartProcessing(failed.VersionId, Now);
            d.FailProcessing(failed.VersionId, "extraction_failed", null);
        });

        var onlyIndexed = await ListAsync(kb, owner.Token, "?status=Indexed");
        var item = Assert.Single(onlyIndexed.GetProperty("items").EnumerateArray());
        Assert.Equal(indexed.Id, item.GetProperty("id").GetGuid());
        Assert.Equal("Indexed", item.GetProperty("status").GetString());
        Assert.Equal("arabic_pdf_low_quality", item.GetProperty("warningCode").GetString());
        Assert.Equal(1, onlyIndexed.GetProperty("totalCount").GetInt32());

        Assert.Equal(failed.Id, Assert.Single((await ListAsync(kb, owner.Token, "?status=Failed")).GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
        Assert.Equal(processing.Id, Assert.Single((await ListAsync(kb, owner.Token, "?status=Processing")).GetProperty("items").EnumerateArray()).GetProperty("id").GetGuid());
    }
}
