using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Conversations;
using EnterpriseRag.Application.Security;
using EnterpriseRag.Domain.Conversations;
using EnterpriseRag.Domain.KnowledgeBases;
using FluentValidation;

namespace EnterpriseRag.Application.Tests.Conversations;

public sealed class ConversationHandlerTests : ConversationFixture
{
    private static CancellationToken Ct => CancellationToken.None;

    [Fact]
    public async Task Create_ReturnsAnEmptyTitledConversationOwnedByTheCaller()
    {
        var dto = await H.CreateConversation().HandleAsync(new CreateConversationCommand(Kb.Id), Ct);

        Assert.Equal((Kb.Id, string.Empty, 0), (dto.KnowledgeBaseId, dto.Title, dto.MessageCount));
        var stored = H.Db.Conversations.Single(c => c.Id == dto.Id);
        Assert.Equal((Author.Id, Kb.Id), (stored.OwnerUserId, stored.KnowledgeBaseId));
    }

    [Fact]
    public async Task Create_101stForTheSameUserAndKb_Is409ConversationLimitReached_ButAnotherKbOrUserIsFine()
    {
        var handler = H.CreateConversation();
        for (var i = 0; i < ConversationLimits.MaxConversationsPerUserPerKb - 1; i++) // Conv already exists: 99 more make 100
        {
            await handler.HandleAsync(new CreateConversationCommand(Kb.Id), Ct);
        }

        var ex = await Assert.ThrowsAsync<CodedConflictException>(() => handler.HandleAsync(new CreateConversationCommand(Kb.Id), Ct));

        Assert.Equal(ConversationCodes.ConversationLimit, ex.Code);
        Assert.Equal(100, H.Db.Conversations.Count(c => c.OwnerUserId == Author.Id && c.KnowledgeBaseId == Kb.Id));
        var otherKb = H.AddKnowledgeBase("Second", Owner.Id);
        otherKb.AddMember(Author.Id, KnowledgeBaseRole.Viewer);
        await handler.HandleAsync(new CreateConversationCommand(otherKb.Id), Ct);
        var other = AddMember(Kb, "other@example.com", KnowledgeBaseRole.Viewer);
        H.SignInAs(other);
        await handler.HandleAsync(new CreateConversationCommand(Kb.Id), Ct);
    }

    [Fact]
    public async Task Create_CountsAndInsertsUnderAPerUserAndKnowledgeBaseLock()
    {
        var handler = H.CreateConversation();
        await handler.HandleAsync(new CreateConversationCommand(Kb.Id), Ct);
        var otherKb = H.AddKnowledgeBase("Second", Owner.Id);
        otherKb.AddMember(Author.Id, KnowledgeBaseRole.Viewer);
        await handler.HandleAsync(new CreateConversationCommand(otherKb.Id), Ct);
        H.SignInAs(AddMember(Kb, "other@example.com", KnowledgeBaseRole.Viewer));
        await handler.HandleAsync(new CreateConversationCommand(Kb.Id), Ct);

        var keys = H.Db.SerializedKeys;
        Assert.Equal(3, keys.Count);
        Assert.Equal(3, keys.Distinct().Count()); // another knowledge base or another user never waits on this one
        Assert.All(keys, k => Assert.DoesNotContain("@", k, StringComparison.Ordinal));
    }

    [Fact]
    public async Task Create_AtTheLimit_ReleasesTheLockSoTheNextCallerIsNotBlocked()
    {
        var handler = H.CreateConversation();
        for (var i = 0; i < ConversationLimits.MaxConversationsPerUserPerKb - 1; i++)
        {
            await handler.HandleAsync(new CreateConversationCommand(Kb.Id), Ct);
        }

        await Assert.ThrowsAsync<CodedConflictException>(() => handler.HandleAsync(new CreateConversationCommand(Kb.Id), Ct));
        await Assert.ThrowsAsync<CodedConflictException>(() => handler.HandleAsync(new CreateConversationCommand(Kb.Id), Ct).WaitAsync(TimeSpan.FromSeconds(5)));
    }

    [Fact]
    public async Task List_ReturnsOnlyMine_NewestFirst_WithMessageCounts_PageSizeCappedAt100()
    {
        var oldest = Conv;
        H.Clock.Advance(TimeSpan.FromMinutes(1));
        var middle = NewConversation(Author, Kb, "middle");
        H.Clock.Advance(TimeSpan.FromMinutes(1));
        var newest = NewConversation(Author, Kb, "newest");
        var other = AddMember(Kb, "other@example.com", KnowledgeBaseRole.Editor);
        NewConversation(other, Kb, "not mine");
        NewConversation(Owner, Kb, "owner's");
        AddQuestion(middle);
        AddAnswer(middle);

        var page = await H.ListConversations().HandleAsync(new ListConversationsQuery(Kb.Id, 1, 20), Ct);

        Assert.Equal([newest.Id, middle.Id, oldest.Id], page.Items.Select(c => c.Id));
        Assert.Equal(3, page.TotalCount);
        Assert.Equal(2, page.Items.Single(c => c.Id == middle.Id).MessageCount);

        for (var i = 0; i < 110; i++)
        {
            NewConversation(Author, Kb, "bulk " + i);
        }

        var big = await H.ListConversations().HandleAsync(new ListConversationsQuery(Kb.Id, 1, 1000), Ct);
        Assert.Equal((100, 100, 113), (big.PageSize, big.Items.Count, big.TotalCount));
        var second = await H.ListConversations().HandleAsync(new ListConversationsQuery(Kb.Id, 2, 100), Ct);
        Assert.Equal(13, second.Items.Count);
        Assert.Empty(big.Items.Select(c => c.Id).Intersect(second.Items.Select(c => c.Id)));
    }

    [Fact]
    public async Task Get_ReturnsTheConversation_WithItsMessageCount()
    {
        AddQuestion(Conv);

        var dto = await H.GetConversation().HandleAsync(new GetConversationQuery(Kb.Id, Conv.Id), Ct);

        Assert.Equal((Conv.Id, 1), (dto.Id, dto.MessageCount));
    }

    [Fact]
    public async Task Get_ConversationOfAnotherKnowledgeBase_Is404()
    {
        var second = H.AddKnowledgeBase("Second", Owner.Id);
        second.AddMember(Author.Id, KnowledgeBaseRole.Viewer);
        var elsewhere = NewConversation(Author, second);

        await Assert.ThrowsAsync<NotFoundException>(() => H.GetConversation().HandleAsync(new GetConversationQuery(Kb.Id, elsewhere.Id), Ct));
        var ok = await H.GetConversation().HandleAsync(new GetConversationQuery(second.Id, elsewhere.Id), Ct);
        Assert.Equal(elsewhere.Id, ok.Id);
    }

    [Fact]
    public async Task Get_UnknownConversation_HasTheSameMessageAsSomeoneElsesConversation()
    {
        var other = AddMember(Kb, "other@example.com", KnowledgeBaseRole.Viewer);
        var theirs = NewConversation(other, Kb);

        var someoneElses = await Assert.ThrowsAsync<NotFoundException>(() => H.GetConversation().HandleAsync(new GetConversationQuery(Kb.Id, theirs.Id), Ct));
        var missing = await Assert.ThrowsAsync<NotFoundException>(() => H.GetConversation().HandleAsync(new GetConversationQuery(Kb.Id, Guid.NewGuid()), Ct));

        Assert.Equal(NotFoundException.Conversation, someoneElses.Message);
        Assert.Equal(someoneElses.Message, missing.Message);
    }

    [Theory]
    [InlineData("  New title  ", "New title")]
    [InlineData("تقرير الإجازات", "تقرير الإجازات")]
    public async Task Rename_TrimsAndSaves(string input, string expected)
    {
        var dto = await H.RenameConversation().HandleAsync(new RenameConversationCommand(Kb.Id, Conv.Id, input), Ct);

        Assert.Equal(expected, dto.Title);
        Assert.Equal(expected, H.Db.Conversations.Single(c => c.Id == Conv.Id).Title);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\n")]
    public async Task Rename_RejectsBlank(string title)
    {
        await Assert.ThrowsAsync<ValidationException>(() => H.RenameConversation().HandleAsync(new RenameConversationCommand(Kb.Id, Conv.Id, title), Ct));
    }

    [Fact]
    public async Task Rename_Accepts120AndRejects121Chars()
    {
        await H.RenameConversation().HandleAsync(new RenameConversationCommand(Kb.Id, Conv.Id, new string('t', 120)), Ct);

        await Assert.ThrowsAsync<ValidationException>(() => H.RenameConversation().HandleAsync(new RenameConversationCommand(Kb.Id, Conv.Id, new string('t', 121)), Ct));
        Assert.Equal(120, H.Db.Conversations.Single(c => c.Id == Conv.Id).Title.Length);
    }

    [Fact]
    public async Task Rename_OtherMembersConversation_Is404BeforeValidation()
    {
        var other = AddMember(Kb, "other@example.com", KnowledgeBaseRole.Editor);
        H.SignInAs(other);

        await Assert.ThrowsAsync<NotFoundException>(() => H.RenameConversation().HandleAsync(new RenameConversationCommand(Kb.Id, Conv.Id, string.Empty), Ct));
        await Assert.ThrowsAsync<NotFoundException>(() => H.RenameConversation().HandleAsync(new RenameConversationCommand(Kb.Id, Conv.Id, "Valid"), Ct));
        Assert.Equal(string.Empty, H.Db.Conversations.Single(c => c.Id == Conv.Id).Title);
    }

    [Fact]
    public async Task Delete_RemovesThatConversationsMessagesAndSourcesOnly()
    {
        var doc = await IndexAsync(Kb.Id, "Policy", "Vacation is 25 days.");
        AddQuestion(Conv);
        AddAnswer(Conv, "25 days [1].", null, Source(1, doc));
        var keep = NewConversation(Author, Kb, "keep");
        AddQuestion(keep);
        AddAnswer(keep, "25 days [1].", null, Source(1, doc));

        await H.DeleteConversation().HandleAsync(new DeleteConversationCommand(Kb.Id, Conv.Id), Ct);

        Assert.DoesNotContain(H.Db.Conversations, c => c.Id == Conv.Id);
        Assert.DoesNotContain(H.Db.ChatMessages, m => m.ConversationId == Conv.Id);
        Assert.Equal(2, H.Db.ChatMessages.Count(m => m.ConversationId == keep.Id));
        Assert.Single(H.Db.ChatMessages.Where(m => m.ConversationId == keep.Id).SelectMany(m => m.Sources));
        Assert.Contains(H.Db.Conversations, c => c.Id == keep.Id);
    }

    [Fact]
    public async Task Delete_AnotherUsersConversation_Is404AndNothingIsDeleted()
    {
        AddQuestion(Conv);
        var other = AddMember(Kb, "other@example.com", KnowledgeBaseRole.Editor);
        H.SignInAs(other);

        await Assert.ThrowsAsync<NotFoundException>(() => H.DeleteConversation().HandleAsync(new DeleteConversationCommand(Kb.Id, Conv.Id), Ct));

        Assert.Contains(H.Db.Conversations, c => c.Id == Conv.Id);
        Assert.Single(H.Db.ChatMessages.Where(m => m.ConversationId == Conv.Id));
    }

    [Fact]
    public async Task Audit_ConversationEntries_HoldIdsOnly_NeverTheTitle()
    {
        var marker = $"QM{Guid.NewGuid():N}";
        var created = await H.CreateConversation().HandleAsync(new CreateConversationCommand(Kb.Id), Ct);
        await H.RenameConversation().HandleAsync(new RenameConversationCommand(Kb.Id, created.Id, marker), Ct);
        await H.DeleteConversation().HandleAsync(new DeleteConversationCommand(Kb.Id, created.Id), Ct);

        var entries = H.Audit.Entries.Where(e => e.Action.StartsWith("conversation.", StringComparison.Ordinal)).ToList();

        Assert.Equal(["conversation.created", "conversation.renamed", "conversation.deleted"], entries.Select(e => e.Action));
        Assert.All(entries, e =>
        {
            Assert.Equal(("Conversation", created.Id.ToString()), (e.TargetType, e.TargetId));
            Assert.DoesNotContain(marker, e.DetailsJson ?? string.Empty, StringComparison.Ordinal);
            Assert.DoesNotContain(marker, e.TargetId!, StringComparison.Ordinal);
        });
        Assert.Contains(Kb.Id.ToString(), entries[0].DetailsJson);
    }
}
