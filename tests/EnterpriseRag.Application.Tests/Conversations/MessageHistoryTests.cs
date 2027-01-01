using EnterpriseRag.Application.Conversations;
using EnterpriseRag.Application.Documents;
using EnterpriseRag.Application.Security;
using EnterpriseRag.Domain.Conversations;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Domain.Indexing;
using EnterpriseRag.Domain.KnowledgeBases;

namespace EnterpriseRag.Application.Tests.Conversations;

public sealed class MessageHistoryTests : ConversationFixture
{
    private static CancellationToken Ct => CancellationToken.None;

    private Task<PagedResult<ChatMessageDto>> ReadAsync(Conversation? conversation = null) =>
        H.ListMessages().HandleAsync(new ListMessagesQuery(Kb.Id, (conversation ?? Conv).Id, 1, 100), Ct);

    private async Task<(Document Doc, ChatMessage Answer)> CitedAnswerAsync(string title = "Vacation policy", int chunkIndex = 0)
    {
        var doc = await IndexAsync(Kb.Id, title, "Employees get 25 vacation days per year.");
        AddQuestion(Conv);
        var answer = AddAnswer(Conv, "25 days [1].", null, Source(1, doc, chunkIndex, 3, 4));
        return (doc, answer);
    }

    private static MessageSourceDto OnlySource(PagedResult<ChatMessageDto> page) =>
        Assert.Single(page.Items.Single(m => m.Role == "Assistant").Sources);

    // RF1: a removed member reads no history; re-adding restores it.
    [Fact]
    public async Task Messages_AfterTheMemberIsRemoved_IsNotFound_AndReadableAgainAfterReAdd()
    {
        await CitedAnswerAsync();
        Kb.RemoveMember(Author.Id);

        await Assert.ThrowsAsync<NotFoundException>(() => ReadAsync());
        await Assert.ThrowsAsync<NotFoundException>(() => H.GetConversation().HandleAsync(new GetConversationQuery(Kb.Id, Conv.Id), Ct));
        await Assert.ThrowsAsync<NotFoundException>(() => H.ListConversations().HandleAsync(new ListConversationsQuery(Kb.Id, 1, 20), Ct));

        Kb.AddMember(Author.Id, KnowledgeBaseRole.Viewer);

        Assert.Equal(2, (await ReadAsync()).TotalCount);
        Assert.Single((await H.ListConversations().HandleAsync(new ListConversationsQuery(Kb.Id, 1, 20), Ct)).Items);
        Assert.Equal(Conv.Id, (await H.GetConversation().HandleAsync(new GetConversationQuery(Kb.Id, Conv.Id), Ct)).Id);
    }

    // RF1: a citation of a deleted document reveals nothing about it.
    [Fact]
    public async Task Messages_CitationOfADeletedDocument_IsUnavailableWithNoTitleHeadingOrPages()
    {
        var (doc, _) = await CitedAnswerAsync("Secret salary bands");
        await AddChunkRowAsync(doc, doc.Versions.Single().Id, 0, "Confidential heading");
        var live = OnlySource(await ReadAsync());
        Assert.True(live.Available);
        Assert.Equal("Secret salary bands", live.Title);

        Doc(doc.Id).Delete(H.Clock.UtcNow);
        var gone = OnlySource(await ReadAsync());

        Assert.False(gone.Available);
        Assert.Equal((null, null, null, null, null), (gone.Title, gone.Heading, gone.PageStart, gone.PageEnd, gone.VersionNumber));
        Assert.False(gone.OlderVersion);
        Assert.Equal((1, doc.Id), (gone.Marker, gone.DocumentId));
    }

    [Fact]
    public async Task Messages_CitationOfADocumentInAnotherKnowledgeBase_IsUnavailable()
    {
        var second = H.AddKnowledgeBase("Second", Owner.Id);
        var foreign = await IndexAsync(second.Id, "Foreign title", "Other knowledge base text.");
        AddQuestion(Conv);
        AddAnswer(Conv, "x [1].", null, Source(1, foreign));

        var source = OnlySource(await ReadAsync());

        Assert.False(source.Available);
        Assert.Null(source.Title);
    }

    [Fact]
    public async Task Messages_CitationReflectsARenameImmediately()
    {
        var (doc, _) = await CitedAnswerAsync("Old title");
        Assert.Equal("Old title", OnlySource(await ReadAsync()).Title);

        Doc(doc.Id).Rename("Brand new title");

        Assert.Equal("Brand new title", OnlySource(await ReadAsync()).Title);
    }

    [Fact]
    public async Task Messages_CitationOfAReplacedVersion_IsAvailableAndOlderVersion()
    {
        var (doc, _) = await CitedAnswerAsync();
        var v1 = doc.Versions.Single();
        var v2 = Doc(doc.Id).AddVersion("v2.pdf", DetectedFileType.Pdf, StorageKeys.For(Kb.Id, doc.Id, Guid.CreateVersion7()), H.Clock.UtcNow);
        Doc(doc.Id).MarkVersionUploading(v2.Id);
        var bytes = System.Text.Encoding.UTF8.GetBytes("%PDF-v2");
        H.Storage.Objects[v2.StorageKey] = bytes;
        Doc(doc.Id).MarkVersionUploaded(v2.Id, Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes)), bytes.Length);
        await IndexVersionAsync(Doc(doc.Id), v2.Id, "Employees now get 30 vacation days.");
        AddAnswer(Conv, "30 days [1].", H.Clock.UtcNow.AddSeconds(1), Source(1, Doc(doc.Id), 0, null, null, v2.Id));

        var page = await ReadAsync();

        var answers = page.Items.Where(m => m.Role == "Assistant").ToList();
        var old = Assert.Single(answers[0].Sources);
        var current = Assert.Single(answers[1].Sources);
        Assert.Equal((true, true, 1, v1.Id), (old.Available, old.OlderVersion, old.VersionNumber, old.VersionId));
        Assert.Equal((true, false, 2, v2.Id), (current.Available, current.OlderVersion, current.VersionNumber, current.VersionId));
        Assert.Equal("Vacation policy", old.Title);
    }

    [Fact]
    public async Task Messages_CitationOfAFailedOrDeletedVersion_IsUnavailable()
    {
        var doc = H.AddDocument(Kb.Id, "Mixed", DocumentVersionStatus.Uploaded, DocumentVersionStatus.Failed, DocumentVersionStatus.Uploading);
        var (ok, failed, unfinished) = (doc.Versions.ElementAt(0), doc.Versions.ElementAt(1), doc.Versions.ElementAt(2));
        AddQuestion(Conv);
        AddAnswer(Conv, "a [1][2][3][4].", null,
            Source(1, doc, 0, null, null, ok.Id), Source(2, doc, 0, null, null, failed.Id), Source(3, doc, 0, null, null, unfinished.Id), Source(4, doc, 0, null, null, Guid.NewGuid()));

        var sources = (await ReadAsync()).Items.Single(m => m.Role == "Assistant").Sources.OrderBy(s => s.Marker).ToList();

        Assert.Equal([true, false, false, false], sources.Select(s => s.Available));
        Assert.All(sources.Skip(1), s => Assert.Equal((null, null, null, null, null), (s.Title, s.Heading, s.PageStart, s.PageEnd, s.VersionNumber)));
    }

    [Fact]
    public async Task Messages_CitationHeading_ComesFromTheLiveChunkRow_NullWhenGone()
    {
        var (doc, _) = await CitedAnswerAsync(chunkIndex: 5);
        var version = doc.Versions.Single();
        Assert.Null(OnlySource(await ReadAsync()).Heading); // no chunk row for index 5 yet
        await AddChunkRowAsync(doc, version.Id, 5, "Annual leave");

        var withHeading = OnlySource(await ReadAsync());

        Assert.Equal(("Annual leave", 3, 4), (withHeading.Heading, withHeading.PageStart, withHeading.PageEnd));

        await H.Db.RemoveChunksOfDocumentAsync(doc.Id, Ct);

        var after = OnlySource(await ReadAsync());
        Assert.Null(after.Heading);
        Assert.True(after.Available); // the document is still there; only the heading row is gone
    }

    [Fact]
    public async Task Messages_CitationHeading_UsesOnlyTheActiveIndexConfiguration_EvenWithDuplicateVersionAndChunkKeys()
    {
        var (doc, _) = await CitedAnswerAsync(chunkIndex: 5);
        var version = doc.Versions.Single();
        await AddChunkRowAsync(doc, version.Id, 5, "Active heading"); // also makes sure the Active configuration exists
        var active = await Indexes().GetActiveAsync(Ct);
        var retired = IndexConfiguration.Create("old-model", 8, 100, 10, IndexConfigurationStatus.Building, H.Clock.UtcNow);
        retired.Retire();
        var building = IndexConfiguration.Create("new-model", 8, 200, 20, IndexConfigurationStatus.Building, H.Clock.UtcNow);
        H.Db.Add(retired);
        H.Db.Add(building);
        // The same (version, chunk) under the other configurations, added AFTER the active row so that "last row wins" and "first row wins" both differ from it.
        H.Db.Add(DocumentChunk.Create(doc.KnowledgeBaseId, doc.Id, version.Id, retired.Id, 5, 10, null, null, "Retired heading", new string('b', 64)));
        H.Db.Add(DocumentChunk.Create(doc.KnowledgeBaseId, doc.Id, version.Id, building.Id, 5, 10, null, null, "Building heading", new string('c', 64)));
        await H.Db.SaveChangesAsync(Ct);
        Assert.NotEqual(active.Id, building.Id);

        Assert.Equal("Active heading", OnlySource(await ReadAsync()).Heading);

        // A chunk that exists only under a non-active configuration gives no heading at all.
        await H.Db.RemoveChunksOfVersionAsync(version.Id, active.Id, Ct);
        Assert.Null(OnlySource(await ReadAsync()).Heading);
    }

    [Fact]
    public async Task Messages_AreReadFromSqlOnly()
    {
        await CitedAnswerAsync();
        Vectors.Searches.Clear();

        var page = await ReadAsync();

        Assert.True(OnlySource(page).Available);
        Assert.Empty(Vectors.Searches);
        Assert.Equal(0, Chat.CallCount);
    }

    [Fact]
    public async Task Messages_CancelledAndFailed_ShowNoTextAndNoSources()
    {
        AddQuestion(Conv, "first question", H.Clock.UtcNow);
        H.Db.Add(ChatMessage.CreateAssistantCancelled(Conv.Id, "en", "answer-v2", H.Clock.UtcNow));
        AddQuestion(Conv, "second question", H.Clock.UtcNow.AddSeconds(1));
        H.Db.Add(ChatMessage.CreateAssistantFailed(Conv.Id, "en", "answer-v2", "chat_unavailable", H.Clock.UtcNow.AddSeconds(1)));

        var assistants = (await ReadAsync()).Items.Where(m => m.Role == "Assistant").ToList();

        Assert.Equal(["Cancelled", "Failed"], assistants.Select(m => m.Status));
        Assert.All(assistants, m => Assert.Equal((string.Empty, 0), (m.Content, m.Sources.Count)));
        Assert.Equal([null, "chat_unavailable"], assistants.Select(m => m.FailureCode));
    }

    [Fact]
    public async Task Messages_OrderedOldestFirst_UserBeforeAssistantOnEqualTimestamps()
    {
        var t = H.Clock.UtcNow;
        var answer2 = AddAnswer(Conv, "second answer", t.AddSeconds(5)); // inserted before its question: order must not depend on insertion
        var question2 = AddQuestion(Conv, "second question", t.AddSeconds(5));
        var answer1 = AddAnswer(Conv, "first answer", t);
        var question1 = AddQuestion(Conv, "first question", t);

        var page = await ReadAsync();

        Assert.Equal([question1.Id, answer1.Id, question2.Id, answer2.Id], page.Items.Select(m => m.Id));
    }

    [Fact]
    public async Task Messages_PageSizeIsCappedAt100_AndPagesDoNotOverlap()
    {
        for (var i = 0; i < 60; i++)
        {
            AddQuestion(Conv, "q" + i, H.Clock.UtcNow.AddSeconds(i));
            AddAnswer(Conv, "a" + i, H.Clock.UtcNow.AddSeconds(i));
        }

        var first = await H.ListMessages().HandleAsync(new ListMessagesQuery(Kb.Id, Conv.Id, 1, 5000), Ct);
        var second = await H.ListMessages().HandleAsync(new ListMessagesQuery(Kb.Id, Conv.Id, 2, 5000), Ct);

        Assert.Equal((100, 100, 120, 20), (first.PageSize, first.Items.Count, first.TotalCount, second.Items.Count));
        Assert.Empty(first.Items.Select(m => m.Id).Intersect(second.Items.Select(m => m.Id)));
    }

    [Fact]
    public async Task Messages_OfAnotherUsersConversation_Are404_EvenForTheKnowledgeBaseOwner()
    {
        await CitedAnswerAsync();
        H.SignInAs(Owner);

        await Assert.ThrowsAsync<NotFoundException>(() => ReadAsync());
    }
}
