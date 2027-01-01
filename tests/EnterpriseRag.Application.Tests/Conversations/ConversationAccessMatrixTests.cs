using EnterpriseRag.Application.Conversations;
using EnterpriseRag.Application.Security;
using EnterpriseRag.Domain.Conversations;
using EnterpriseRag.Domain.Identity;
using EnterpriseRag.Domain.KnowledgeBases;

namespace EnterpriseRag.Application.Tests.Conversations;

/// <summary>Every conversation handler against every persona: only the author reads, changes or deletes a conversation.</summary>
public sealed class ConversationAccessMatrixTests
{
    public enum Persona
    {
        AuthorViewer,
        AuthorEditor,
        AuthorOwner,
        OtherViewer,
        OtherEditor,
        KbOwnerNotAuthor,
        AdminNonMember,
        NonMember,
        RemovedMember,
        SoftDeletedKb,
        Anonymous,
    }

    public static readonly string[] Routes = ["get", "rename", "delete", "messages", "list", "create"];

    public static TheoryData<string, Persona> Cases()
    {
        var data = new TheoryData<string, Persona>();
        foreach (var route in Routes)
        {
            foreach (var persona in Enum.GetValues<Persona>())
            {
                data.Add(route, persona);
            }
        }

        return data;
    }

    private enum Outcome
    {
        Ok,
        NotFound,
        Denied,
    }

    private static bool IsAuthor(Persona p) => p is Persona.AuthorViewer or Persona.AuthorEditor or Persona.AuthorOwner;

    private static bool IsMember(Persona p) => IsAuthor(p) || p is Persona.OtherViewer or Persona.OtherEditor or Persona.KbOwnerNotAuthor;

    private static Outcome Expected(string route, Persona persona)
    {
        if (persona == Persona.Anonymous)
        {
            return Outcome.Denied; // the API maps AccessDeniedException without a user to 401
        }

        var collectionRoute = route is "list" or "create"; // these touch only the caller's own conversations: any member may call them
        return (collectionRoute ? IsMember(persona) : IsAuthor(persona)) ? Outcome.Ok : Outcome.NotFound;
    }

    [Theory]
    [MemberData(nameof(Cases))]
    public async Task Handlers_ByPersona(string route, Persona persona)
    {
        var f = new ConversationFixture();
        var actor = await ArrangeAsync(f, persona);
        var conversationId = f.Conv.Id;
        f.AddQuestion(f.Conv);
        f.AddAnswer(f.Conv);
        Func<Task<object>> call = route switch
        {
            "get" => async () => await f.H.GetConversation().HandleAsync(new GetConversationQuery(f.Kb.Id, conversationId), CancellationToken.None),
            "rename" => async () => await f.H.RenameConversation().HandleAsync(new RenameConversationCommand(f.Kb.Id, conversationId, "Renamed"), CancellationToken.None),
            "delete" => async () =>
            {
                await f.H.DeleteConversation().HandleAsync(new DeleteConversationCommand(f.Kb.Id, conversationId), CancellationToken.None);
                return new object();
            },
            "messages" => async () => await f.H.ListMessages().HandleAsync(new ListMessagesQuery(f.Kb.Id, conversationId, 1, 20), CancellationToken.None),
            "list" => async () => await f.H.ListConversations().HandleAsync(new ListConversationsQuery(f.Kb.Id, 1, 20), CancellationToken.None),
            "create" => async () => await f.H.CreateConversation().HandleAsync(new CreateConversationCommand(f.Kb.Id), CancellationToken.None),
            _ => throw new ArgumentOutOfRangeException(nameof(route)),
        };

        var expected = Expected(route, persona);
        switch (expected)
        {
            case Outcome.Ok:
                var result = await call();
                if (route == "list" && !IsAuthor(persona))
                {
                    Assert.Empty(((PagedResult<ConversationDto>)result).Items); // another member sees none of the author's conversations
                }

                break;
            case Outcome.NotFound:
                var notFound = await Assert.ThrowsAsync<NotFoundException>(call);
                Assert.Equal(ExpectedNotFoundMessage(route, persona), notFound.Message);
                break;
            default:
                await Assert.ThrowsAsync<AccessDeniedException>(call);
                break;
        }

        // A refused call changes nothing.
        if (expected != Outcome.Ok)
        {
            var stored = f.H.Db.Conversations.Single(c => c.Id == conversationId);
            Assert.Equal(string.Empty, stored.Title);
            Assert.Equal(2, f.H.Db.ChatMessages.Count(m => m.ConversationId == conversationId));
            Assert.Single(f.H.Db.Conversations);
        }

        _ = actor;
    }

    /// <summary>
    /// Policy first: whoever cannot see the knowledge base gets the knowledge base message for ANY conversation id; a member who is not the
    /// author gets the conversation message. Both are pinned so a lookup-first implementation (which would answer a removed member with
    /// "Conversation not found." for unknown ids only) cannot pass.
    /// </summary>
    private static string ExpectedNotFoundMessage(string route, Persona persona) =>
        persona is Persona.RemovedMember or Persona.NonMember or Persona.SoftDeletedKb or Persona.AdminNonMember
            ? NotFoundException.KnowledgeBase
            : NotFoundException.Conversation;

    [Theory]
    [InlineData("get")]
    [InlineData("rename")]
    [InlineData("delete")]
    [InlineData("messages")]
    public async Task RemovedMember_GetsTheSameMessage_ForTheirOwnConversationAndForAnUnknownId(string route)
    {
        var f = new ConversationFixture();
        f.AddQuestion(f.Conv);
        await ArrangeAsync(f, Persona.RemovedMember);

        var own = await Assert.ThrowsAsync<NotFoundException>(() => Call(f, route, f.Conv.Id));
        var unknown = await Assert.ThrowsAsync<NotFoundException>(() => Call(f, route, Guid.NewGuid()));

        Assert.Equal(NotFoundException.KnowledgeBase, own.Message);
        Assert.Equal(own.Message, unknown.Message);
    }

    [Theory]
    [InlineData(Persona.NonMember)]
    [InlineData(Persona.AdminNonMember)]
    [InlineData(Persona.SoftDeletedKb)]
    public async Task OutsideTheKnowledgeBase_UnknownAndExistingConversationIds_GiveTheKnowledgeBaseMessage(Persona persona)
    {
        var f = new ConversationFixture();
        await ArrangeAsync(f, persona);

        foreach (var id in new[] { f.Conv.Id, Guid.NewGuid() })
        {
            var ex = await Assert.ThrowsAsync<NotFoundException>(() => Call(f, "get", id));
            Assert.Equal(NotFoundException.KnowledgeBase, ex.Message);
        }
    }

    [Fact]
    public async Task Member_GetsTheConversationMessage_ForAnUnknownIdAndForSomeoneElsesConversation()
    {
        var f = new ConversationFixture();
        await ArrangeAsync(f, Persona.OtherViewer);

        foreach (var id in new[] { f.Conv.Id, Guid.NewGuid() })
        {
            var ex = await Assert.ThrowsAsync<NotFoundException>(() => Call(f, "get", id));
            Assert.Equal(NotFoundException.Conversation, ex.Message);
        }
    }

    private static async Task<object> Call(ConversationFixture f, string route, Guid id)
    {
        switch (route)
        {
            case "get":
                return await f.H.GetConversation().HandleAsync(new GetConversationQuery(f.Kb.Id, id), CancellationToken.None);
            case "rename":
                return await f.H.RenameConversation().HandleAsync(new RenameConversationCommand(f.Kb.Id, id, "Renamed"), CancellationToken.None);
            case "delete":
                await f.H.DeleteConversation().HandleAsync(new DeleteConversationCommand(f.Kb.Id, id), CancellationToken.None);
                return new object();
            default:
                return await f.H.ListMessages().HandleAsync(new ListMessagesQuery(f.Kb.Id, id, 1, 20), CancellationToken.None);
        }
    }

    private static Task<User> ArrangeAsync(ConversationFixture f, Persona persona)
    {
        User actor = f.Author;
        switch (persona)
        {
            case Persona.AuthorViewer:
                break;
            case Persona.AuthorEditor:
                f.Kb.ChangeMemberRole(f.Author.Id, KnowledgeBaseRole.Editor);
                break;
            case Persona.AuthorOwner:
                f.Kb.ChangeMemberRole(f.Author.Id, KnowledgeBaseRole.Owner);
                break;
            case Persona.OtherViewer:
                actor = f.AddMember(f.Kb, "viewer2@example.com", KnowledgeBaseRole.Viewer);
                break;
            case Persona.OtherEditor:
                actor = f.AddMember(f.Kb, "editor2@example.com", KnowledgeBaseRole.Editor);
                break;
            case Persona.KbOwnerNotAuthor:
                actor = f.Owner;
                break;
            case Persona.AdminNonMember:
                actor = f.H.AddUser("admin@example.com", "Admin", role: GlobalRole.Admin);
                break;
            case Persona.NonMember:
                actor = f.H.AddUser("stranger@example.com", "Stranger");
                break;
            case Persona.RemovedMember:
                f.Kb.RemoveMember(f.Author.Id);
                break;
            case Persona.SoftDeletedKb:
                f.Kb.MarkDeleted(f.H.Clock.UtcNow);
                break;
            case Persona.Anonymous:
                f.H.CurrentUser.Set(null, false);
                return Task.FromResult(actor);
        }

        f.H.SignInAs(actor);
        return Task.FromResult(actor);
    }
}
