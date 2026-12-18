using System.Net;
using EnterpriseRag.API.IntegrationTests.Support;
using EnterpriseRag.Domain.KnowledgeBases;
using Microsoft.EntityFrameworkCore;
using static EnterpriseRag.API.IntegrationTests.Support.DocumentApi;
using static EnterpriseRag.API.IntegrationTests.Support.KnowledgeBaseApi;

namespace EnterpriseRag.API.IntegrationTests;

/// <summary>
/// Every document endpoint × every persona against real SQL. Anonymous 401; non-members 404 (never 403); members below
/// the required role 403; cross-knowledge-base ids 404. A rejected request must leave documents, versions and the
/// object store untouched.
/// </summary>
[Collection(ApiDatabaseCollection.Name)]
public sealed class DocumentAuthorizationMatrixTests(ApiDatabaseFixture db) : IAsyncLifetime
{
    public enum Persona { Anonymous, NonMember, Viewer, Editor, Owner }

    /// <summary>
    /// <c>Kb</c> holds <c>Doc</c> (version <c>Version</c>) and <c>Doc2</c>; <c>OtherKb</c> (owned by the non-member persona)
    /// holds <c>OtherDoc</c> (version <c>OtherVersion</c>).
    /// </summary>
    private sealed record World(
        Guid Kb, Guid Doc, Guid Version, string ETag, Guid Doc2, Guid Version2, Guid OtherKb, Guid OtherDoc, Guid OtherVersion);

    private sealed record Endpoint(HttpMethod Method, Func<World, string> Url, Func<HttpContent?> Content, bool IfMatch = false);

    private static Func<HttpContent?> Upload() => () => Multipart(Txt(), "matrix.txt");

    private static Func<HttpContent?> Json(string title) => () => System.Net.Http.Json.JsonContent.Create(new { title });

    private static Func<HttpContent?> None() => () => null;

    // endpoint -> expected status for Anonymous / NonMember / Viewer / Editor / Owner.
    private static readonly Dictionary<string, (Endpoint Endpoint, int[] Expected)> Matrix = new()
    {
        ["List"] = (new(HttpMethod.Get, w => DocsUrl(w.Kb), None()), [401, 404, 200, 200, 200]),
        ["Get"] = (new(HttpMethod.Get, w => DocUrl(w.Kb, w.Doc), None()), [401, 404, 200, 200, 200]),
        ["Download"] = (new(HttpMethod.Get, w => ContentUrl(w.Kb, w.Doc, w.Version), None()), [401, 404, 200, 200, 200]),
        ["Upload"] = (new(HttpMethod.Post, w => DocsUrl(w.Kb), Upload()), [401, 404, 403, 201, 201]),
        ["Replace"] = (new(HttpMethod.Post, w => VersionsUrl(w.Kb, w.Doc), Upload()), [401, 404, 403, 201, 201]),
        ["Rename"] = (new(HttpMethod.Patch, w => DocUrl(w.Kb, w.Doc), Json("Renamed"), IfMatch: true), [401, 404, 403, 200, 200]),
        ["Delete"] = (new(HttpMethod.Delete, w => DocUrl(w.Kb, w.Doc), None()), [401, 404, 403, 204, 204]),
        // Role check before the precondition: only a member who may rename sees the 428 for a missing If-Match.
        ["Rename_NoIfMatch"] = (new(HttpMethod.Patch, w => DocUrl(w.Kb, w.Doc), Json("Renamed")), [401, 404, 403, 428, 428]),

        // IDOR: a document id of the OTHER knowledge base through this KB's route (and vice versa) is a plain 404 for
        // every member who is allowed to try; a member whose role is too low is refused on the role first.
        ["Get_OtherKbDocViaThisKb"] = (new(HttpMethod.Get, w => DocUrl(w.Kb, w.OtherDoc), None()), [401, 404, 404, 404, 404]),
        ["Download_OtherKbDocViaThisKb"] = (new(HttpMethod.Get, w => ContentUrl(w.Kb, w.OtherDoc, w.OtherVersion), None()), [401, 404, 404, 404, 404]),
        ["Replace_OtherKbDocViaThisKb"] = (new(HttpMethod.Post, w => VersionsUrl(w.Kb, w.OtherDoc), Upload()), [401, 404, 403, 404, 404]),
        ["Rename_OtherKbDocViaThisKb"] = (new(HttpMethod.Patch, w => DocUrl(w.Kb, w.OtherDoc), Json("Hijacked"), IfMatch: true), [401, 404, 403, 404, 404]),
        ["Delete_OtherKbDocViaThisKb"] = (new(HttpMethod.Delete, w => DocUrl(w.Kb, w.OtherDoc), None()), [401, 404, 403, 404, 404]),
        ["Get_VictimDocViaOtherKb"] = (new(HttpMethod.Get, w => DocUrl(w.OtherKb, w.Doc), None()), [401, 404, 404, 404, 404]),
        ["Download_VictimDocViaOtherKb"] = (new(HttpMethod.Get, w => ContentUrl(w.OtherKb, w.Doc, w.Version), None()), [401, 404, 404, 404, 404]),
        ["Delete_VictimDocViaOtherKb"] = (new(HttpMethod.Delete, w => DocUrl(w.OtherKb, w.Doc), None()), [401, 404, 404, 404, 404]),
        // A version id of another document (same KB, other KB) never downloads.
        ["Download_VersionOfOtherDocument"] = (new(HttpMethod.Get, w => ContentUrl(w.Kb, w.Doc, w.Version2), None()), [401, 404, 404, 404, 404]),
        ["Download_VersionOfOtherKbDocument"] = (new(HttpMethod.Get, w => ContentUrl(w.Kb, w.Doc, w.OtherVersion), None()), [401, 404, 404, 404, 404]),
        ["Download_UnknownVersion"] = (new(HttpMethod.Get, w => ContentUrl(w.Kb, w.Doc, Guid.NewGuid()), None()), [401, 404, 404, 404, 404]),
    };

    public static TheoryData<string, Persona> Cases()
    {
        var data = new TheoryData<string, Persona>();
        foreach (var name in Matrix.Keys)
        {
            foreach (var persona in Enum.GetValues<Persona>())
            {
                data.Add(name, persona);
            }
        }

        return data;
    }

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

    private async Task<(int Documents, int Versions, int Files)> CountsAsync() =>
        await ApiDatabaseFixture.WithDbAsync(_factory, async context =>
        (await context.Documents.IgnoreQueryFilters().CountAsync(),
            await context.Set<EnterpriseRag.Domain.Documents.DocumentVersion>().IgnoreQueryFilters().CountAsync(),
            FileCount(_factory)));

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Endpoint_ReturnsExpectedStatus_ForPersona(string endpointName, Persona persona)
    {
        var owner = await CreateUserAsync(_factory, "owner");
        var editor = await CreateUserAsync(_factory, "editor");
        var viewer = await CreateUserAsync(_factory, "viewer");
        var nonMember = await CreateUserAsync(_factory, "nonmember");
        var (kb, _) = await CreateKbAsync(_client, owner.Token, "Victim KB");
        await AddMemberAsync(_client, owner.Token, kb, editor.Id, KnowledgeBaseRole.Editor);
        await AddMemberAsync(_client, owner.Token, kb, viewer.Id, KnowledgeBaseRole.Viewer);
        var (otherKb, _) = await CreateKbAsync(_client, nonMember.Token, "Other KB");

        var doc = await UploadOkAsync(_client, owner.Token, kb, Txt(), "victim.txt");
        var doc2 = await UploadOkAsync(_client, owner.Token, kb, Pdf(), "second.pdf");
        var otherDoc = await UploadOkAsync(_client, nonMember.Token, otherKb, Txt(), "other.txt");
        var world = new World(kb, doc.Id, doc.VersionId, doc.ETag, doc2.Id, doc2.VersionId, otherKb, otherDoc.Id, otherDoc.VersionId);

        var token = persona switch
        {
            Persona.Anonymous => null,
            Persona.NonMember => nonMember.Token,
            Persona.Viewer => viewer.Token,
            Persona.Editor => editor.Token,
            _ => owner.Token,
        };
        var (endpoint, expectedByPersona) = Matrix[endpointName];
        var expected = expectedByPersona[(int)persona];
        var before = await CountsAsync();

        var response = await SendContentAsync(_client, endpoint.Method, endpoint.Url(world), token, endpoint.Content(),
            endpoint.IfMatch ? doc.ETag : null);

        Assert.True((int)response.StatusCode == expected,
            $"{endpointName} as {persona}: expected {expected}, got {(int)response.StatusCode} {await response.Content.ReadAsStringAsync()}");
        if (expected >= 400)
        {
            Assert.Equal(before, await CountsAsync());
            Assert.False(response.Headers.Contains("ETag"));
            // The victim's document is still intact and downloadable after any rejected request.
            var check = await SendAsync(_client, HttpMethod.Get, ContentUrl(kb, doc.Id, doc.VersionId), owner.Token);
            Assert.Equal(HttpStatusCode.OK, check.StatusCode);
        }
    }

    [Fact]
    public async Task NonMember404_BodyIdenticalToMissingKb()
    {
        var owner = await CreateUserAsync(_factory, "owner");
        var stranger = await CreateUserAsync(_factory, "stranger");
        var (kb, _) = await CreateKbAsync(_client, owner.Token);
        var doc = await UploadOkAsync(_client, owner.Token, kb, Txt(), "a.txt");
        var missingKb = Guid.NewGuid();

        var pairs = new (Func<Guid, string> Url, HttpMethod Method, Func<HttpContent?> Content)[]
        {
            (k => DocsUrl(k), HttpMethod.Get, None()),
            (k => DocUrl(k, doc.Id), HttpMethod.Get, None()),
            (k => ContentUrl(k, doc.Id, doc.VersionId), HttpMethod.Get, None()),
            (k => DocsUrl(k), HttpMethod.Post, Upload()),
            (k => VersionsUrl(k, doc.Id), HttpMethod.Post, Upload()),
            (k => DocUrl(k, doc.Id), HttpMethod.Delete, None()),
        };
        foreach (var (url, method, content) in pairs)
        {
            var asStranger = await SendContentAsync(_client, method, url(kb), stranger.Token, content(), ifMatch: doc.ETag);
            var forMissing = await SendContentAsync(_client, method, url(missingKb), stranger.Token, content(), ifMatch: doc.ETag);

            Assert.Equal(HttpStatusCode.NotFound, asStranger.StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, forMissing.StatusCode);
            Assert.Equal(NormalizeProblem(await JsonAsync(forMissing)), NormalizeProblem(await JsonAsync(asStranger)));
        }
    }

    [Fact]
    public async Task OtherKbDocument_404_BodyIdenticalToMissingDocument()
    {
        var owner = await CreateUserAsync(_factory, "owner");
        var (kb, _) = await CreateKbAsync(_client, owner.Token, "A");
        var (otherKb, _) = await CreateKbAsync(_client, owner.Token, "B");
        var inB = await UploadOkAsync(_client, owner.Token, otherKb, Txt(), "b.txt");

        var viaWrongKb = await SendAsync(_client, HttpMethod.Get, DocUrl(kb, inB.Id), owner.Token);
        var missing = await SendAsync(_client, HttpMethod.Get, DocUrl(kb, Guid.NewGuid()), owner.Token);

        Assert.Equal(HttpStatusCode.NotFound, viaWrongKb.StatusCode);
        Assert.Equal(NormalizeProblem(await JsonAsync(missing)), NormalizeProblem(await JsonAsync(viaWrongKb)));
    }

    [Fact]
    public async Task GlobalAdmin_WhoIsNotAMember_Gets404()
    {
        var owner = await CreateUserAsync(_factory, "owner");
        var admin = await CreateUserAsync(_factory, "admin", EnterpriseRag.Domain.Identity.GlobalRole.Admin);
        var (kb, _) = await CreateKbAsync(_client, owner.Token);
        var doc = await UploadOkAsync(_client, owner.Token, kb, Txt(), "a.txt");

        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(_client, HttpMethod.Get, DocUrl(kb, doc.Id), admin.Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound,
            (await UploadAsync(_client, admin.Token, kb, Txt(), "x.txt")).StatusCode);
    }

    [Fact]
    public async Task RemovedMember_LosesAccessImmediately()
    {
        var owner = await CreateUserAsync(_factory, "owner");
        var editor = await CreateUserAsync(_factory, "editor");
        var (kb, _) = await CreateKbAsync(_client, owner.Token);
        await AddMemberAsync(_client, owner.Token, kb, editor.Id, KnowledgeBaseRole.Editor);
        var doc = await UploadOkAsync(_client, editor.Token, kb, Txt(), "a.txt");
        var remove = await SendAsync(_client, HttpMethod.Delete, $"{Root}/{kb}/members/{editor.Id}", owner.Token);
        Assert.Equal(HttpStatusCode.NoContent, remove.StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(_client, HttpMethod.Get, DocUrl(kb, doc.Id), editor.Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await UploadAsync(_client, editor.Token, kb, Txt(), "b.txt")).StatusCode);
    }

    [Fact]
    public async Task DeletedKnowledgeBase_MakesItsDocumentsUnreachable()
    {
        var owner = await CreateUserAsync(_factory, "owner");
        var (kb, _) = await CreateKbAsync(_client, owner.Token);
        var doc = await UploadOkAsync(_client, owner.Token, kb, Txt(), "a.txt");
        Assert.Equal(HttpStatusCode.NoContent, (await SendAsync(_client, HttpMethod.Delete, $"{Root}/{kb}", owner.Token)).StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(_client, HttpMethod.Get, DocUrl(kb, doc.Id), owner.Token)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await SendAsync(_client, HttpMethod.Get, ContentUrl(kb, doc.Id, doc.VersionId), owner.Token)).StatusCode);
    }
}
