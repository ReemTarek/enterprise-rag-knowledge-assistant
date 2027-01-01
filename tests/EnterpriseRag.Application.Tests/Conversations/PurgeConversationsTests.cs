using EnterpriseRag.Application.Documents;
using EnterpriseRag.Domain.Conversations;
using EnterpriseRag.Domain.Documents;

namespace EnterpriseRag.Application.Tests.Conversations;

public sealed class PurgeConversationsTests : ConversationFixture
{
    private static CancellationToken Ct => CancellationToken.None;

    private TimeSpan PastGrace => TimeSpan.FromMinutes(H.StorageOptions.PurgeGraceMinutes + 1);

    private async Task<Document> CitingConversationAsync(Conversation conversation, Document? doc = null)
    {
        doc ??= await IndexAsync(conversation.KnowledgeBaseId, "Policy " + Guid.NewGuid().ToString("N")[..6], "Vacation is 25 days.");
        AddQuestion(conversation);
        AddAnswer(conversation, "25 days [1].", null, Source(1, doc));
        return doc;
    }

    [Fact]
    public async Task Purge_KbSoftDeletedPastGrace_HardDeletesConversationsMessagesAndSources()
    {
        await CitingConversationAsync(Conv);
        var second = NewConversation(Author, Kb, "second");
        await CitingConversationAsync(second);
        var keepKb = H.AddKnowledgeBase("Keep", Owner.Id);
        keepKb.AddMember(Author.Id, EnterpriseRag.Domain.KnowledgeBases.KnowledgeBaseRole.Viewer);
        var kept = NewConversation(Author, keepKb, "kept");
        await CitingConversationAsync(kept);
        Kb.MarkDeleted(H.Clock.UtcNow);
        H.Clock.Advance(PastGrace);

        var result = await H.PurgeDeletedDocuments().HandleAsync(Ct);

        Assert.Equal(2, result.ConversationsPurged);
        Assert.Equal([kept.Id], H.Db.Conversations.Select(c => c.Id));
        Assert.All(H.Db.ChatMessages, m => Assert.Equal(kept.Id, m.ConversationId));
        Assert.Equal(2, H.Db.ChatMessages.Count());
        Assert.Single(H.Db.ChatMessages.SelectMany(m => m.Sources));
    }

    [Fact]
    public async Task Purge_KbWithinGrace_KeepsConversations()
    {
        await CitingConversationAsync(Conv);
        Kb.MarkDeleted(H.Clock.UtcNow);
        H.Clock.Advance(TimeSpan.FromMinutes(H.StorageOptions.PurgeGraceMinutes - 5));

        var result = await H.PurgeDeletedDocuments().HandleAsync(Ct);

        Assert.Equal(0, result.ConversationsPurged);
        Assert.Single(H.Db.Conversations);
        Assert.Equal(2, H.Db.ChatMessages.Count());
    }

    [Fact]
    public async Task Purge_LiveKb_KeepsConversations()
    {
        await CitingConversationAsync(Conv);
        H.Clock.Advance(TimeSpan.FromDays(30));

        var result = await H.PurgeDeletedDocuments().HandleAsync(Ct);

        Assert.Equal(0, result.ConversationsPurged);
        Assert.Single(H.Db.Conversations);
    }

    [Fact]
    public async Task Purge_PurgedDocument_DeletesItsMessageSourcesButKeepsTheMessages()
    {
        var gone = await CitingConversationAsync(Conv);
        var other = await IndexAsync(Kb.Id, "Other", "Other text.");
        AddQuestion(Conv);
        AddAnswer(Conv, "other [1].", H.Clock.UtcNow.AddSeconds(1), Source(1, other));
        Doc(gone.Id).Delete(H.Clock.UtcNow);
        H.Clock.Advance(PastGrace);

        var result = await H.PurgeDeletedDocuments().HandleAsync(Ct);

        Assert.Equal(1, result.DocumentsPurged);
        Assert.Equal(0, result.ConversationsPurged);
        Assert.Equal(4, H.Db.ChatMessages.Count()); // both questions and both answers stay
        var remaining = Assert.Single(H.Db.ChatMessages.SelectMany(m => m.Sources));
        Assert.Equal(other.Id, remaining.DocumentId);
        Assert.Contains(H.Db.ChatMessages, m => m.Content == "25 days [1]."); // the text of the answer stays
    }

    [Fact]
    public async Task Purge_CountsConversations_AndIsIdempotent()
    {
        await CitingConversationAsync(Conv);
        Kb.MarkDeleted(H.Clock.UtcNow);
        H.Clock.Advance(PastGrace);

        var first = await H.PurgeDeletedDocuments().HandleAsync(Ct);
        var again = await H.PurgeDeletedDocuments().HandleAsync(Ct);

        Assert.Equal(1, first.ConversationsPurged);
        Assert.Equal(0, again.ConversationsPurged);
        Assert.Equal(0, again.Failures);
        var entry = Assert.Single(H.Audit.Entries, e => e.Action == "conversation.purged");
        Assert.Equal(("KnowledgeBase", Kb.Id.ToString()), (entry.TargetType, entry.TargetId));
        Assert.Contains("\"conversations\":1", entry.DetailsJson);
    }

    [Fact]
    public async Task Purge_ConversationsOfAKbWithoutDocuments_StillGoAfterGrace()
    {
        AddQuestion(Conv);
        Kb.MarkDeleted(H.Clock.UtcNow);
        H.Clock.Advance(PastGrace);

        var result = await H.PurgeDeletedDocuments().HandleAsync(Ct);

        Assert.Equal(1, result.ConversationsPurged);
        Assert.Empty(H.Db.Conversations);
        Assert.Empty(H.Db.ChatMessages);
    }

    [Fact]
    public async Task Purge_DocumentPurgeFailing_StillPurgesConversationsAndKeepsTheDocument()
    {
        var doc = await CitingConversationAsync(Conv);
        Doc(doc.Id).Delete(H.Clock.UtcNow);
        Kb.MarkDeleted(H.Clock.UtcNow);
        H.Clock.Advance(PastGrace);
        H.Vectors.Before = (operation, _) =>
        {
            if (operation == "DeleteByDocumentAsync")
            {
                throw new HttpRequestException("qdrant down");
            }
        };

        var result = await H.PurgeDeletedDocuments().HandleAsync(Ct);

        Assert.Equal(1, result.ConversationsPurged);
        Assert.Equal(1, result.Failures);
        Assert.Equal(0, result.DocumentsPurged);
        Assert.Contains(H.Db.AllDocuments, d => d.Id == doc.Id);
    }

    [Fact]
    public async Task Purge_ExistingResultShape_IsUnchangedWhenThereAreNoConversations()
    {
        Assert.Equal(new PurgeResult(0, 0, 0), await H.PurgeDeletedDocuments().HandleAsync(Ct));
    }
}
