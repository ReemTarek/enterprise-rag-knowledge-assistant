using System.Net;
using EnterpriseRag.API.IntegrationTests.Support;
using EnterpriseRag.Domain.Identity;
using EnterpriseRag.Domain.KnowledgeBases;
using static EnterpriseRag.API.IntegrationTests.Support.KnowledgeBaseApi;

namespace EnterpriseRag.API.IntegrationTests;

/// <summary>
/// The answer route × every persona against real SQL. Anonymous 401; every member (Viewer, Editor, Owner) may ask; a non-member, an
/// admin who is not a member, a user removed from the knowledge base and anyone asking about a soft-deleted or unknown knowledge
/// base all get the same 404. A refused request must not reach Ollama or the vector store.
/// </summary>
[Collection(ApiDatabaseCollection.Name)]
public sealed class AnswerAuthorizationMatrixTests(ApiDatabaseFixture db) : IAsyncLifetime
{
    public enum Persona { Anonymous, NonMember, AdminNonMember, Viewer, Editor, Owner }

    private const string Question = "How many vacation days do employees have?";

    private AnswerWorld _world = null!;
    private TestUser _owner = null!;
    private TestUser _editor = null!;
    private TestUser _viewer = null!;
    private TestUser _nonMember = null!;
    private TestUser _admin = null!;
    private Guid _kb;

    public async Task InitializeAsync()
    {
        _world = AnswerWorld.Create(db);
        _owner = await CreateUserAsync(_world.Factory, "owner");
        _editor = await CreateUserAsync(_world.Factory, "editor");
        _viewer = await CreateUserAsync(_world.Factory, "viewer");
        _nonMember = await CreateUserAsync(_world.Factory, "nonmember");
        _admin = await CreateUserAsync(_world.Factory, "admin", GlobalRole.Admin);
        (_kb, _) = await CreateKbAsync(_world.Client, _owner.Token, "Victim KB");
        await AddMemberAsync(_world.Client, _owner.Token, _kb, _editor.Id, KnowledgeBaseRole.Editor);
        await AddMemberAsync(_world.Client, _owner.Token, _kb, _viewer.Id, KnowledgeBaseRole.Viewer);
        await _world.AddDocumentAsync(_owner.Token, _kb, "Leave policy", "leave.txt", "Employees have 25 vacation days per year and every vacation day counts.");
        _world.Chat.Handler = _ => "Twenty five days [1].";
    }

    public async Task DisposeAsync() => await _world.DisposeAsync();

    private string? TokenOf(Persona persona) => persona switch
    {
        Persona.Anonymous => null,
        Persona.NonMember => _nonMember.Token,
        Persona.AdminNonMember => _admin.Token,
        Persona.Viewer => _viewer.Token,
        Persona.Editor => _editor.Token,
        _ => _owner.Token,
    };

    [Theory]
    [InlineData(Persona.Anonymous, 401)]
    [InlineData(Persona.NonMember, 404)]
    [InlineData(Persona.AdminNonMember, 404)]
    [InlineData(Persona.Viewer, 200)]
    [InlineData(Persona.Editor, 200)]
    [InlineData(Persona.Owner, 200)]
    public async Task Answer_ReturnsExpectedStatus_ForPersona(Persona persona, int expected)
    {
        var response = await _world.AskAsync(TokenOf(persona), _kb, Question);

        Assert.Equal(expected, (int)response.StatusCode);
        if (expected != 200)
        {
            Assert.Equal(0, _world.Chat.CallCount);
            Assert.Equal(0, _world.Store.SearchCalls);
        }
    }

    [Fact]
    public async Task Answer_NonMemberBody_IsIdenticalToTheBodyForAnUnknownKnowledgeBase()
    {
        var nonMember = await _world.AskAsync(_nonMember.Token, _kb, Question);
        var unknown = await _world.AskAsync(_nonMember.Token, Guid.NewGuid(), Question);
        var admin = await _world.AskAsync(_admin.Token, _kb, Question);

        Assert.Equal(HttpStatusCode.NotFound, nonMember.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        var expected = NormalizeProblem(await JsonAsync(unknown));
        Assert.Equal(expected, NormalizeProblem(await JsonAsync(nonMember)));
        Assert.Equal(expected, NormalizeProblem(await JsonAsync(admin)));
    }

    [Fact]
    public async Task Answer_NonMemberWithAnInvalidQuestion_Gets404_NotA400()
    {
        var response = await _world.AskAsync(_nonMember.Token, _kb, "");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode); // the membership check precedes validation: no existence oracle
    }

    [Fact]
    public async Task Answer_AfterTheMemberIsRemoved_IsNotFound()
    {
        Assert.Equal(HttpStatusCode.OK, (await _world.AskAsync(_viewer.Token, _kb, Question)).StatusCode);

        var removed = await SendAsync(_world.Client, HttpMethod.Delete, $"{Root}/{_kb}/members/{_viewer.Id}", _owner.Token);
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);

        Assert.Equal(HttpStatusCode.NotFound, (await _world.AskAsync(_viewer.Token, _kb, Question)).StatusCode);
    }

    [Fact]
    public async Task Answer_SoftDeletedKnowledgeBase_IsNotFound_ForItsFormerOwner()
    {
        var rowVersion = await RowVersionAsync(_world.Client, _owner.Token, _kb);
        var deleted = await SendAsync(_world.Client, HttpMethod.Delete, $"{Root}/{_kb}", _owner.Token, ifMatch: Quote(rowVersion));
        Assert.True(deleted.StatusCode is HttpStatusCode.NoContent, $"delete failed: {deleted.StatusCode}");

        var response = await _world.AskAsync(_owner.Token, _kb, Question);

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
        Assert.Equal(0, _world.Chat.CallCount);
    }

    [Fact]
    public async Task Answer_AdminWhoIsAMember_MayAsk_LikeAnyMember()
    {
        await AddMemberAsync(_world.Client, _owner.Token, _kb, _admin.Id, KnowledgeBaseRole.Viewer);

        Assert.Equal(HttpStatusCode.OK, (await _world.AskAsync(_admin.Token, _kb, Question)).StatusCode);
    }

    [Fact]
    public async Task Answer_GarbageBearerToken_Is401()
    {
        var response = await _world.AskAsync("not-a-token", _kb, Question);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }
}
