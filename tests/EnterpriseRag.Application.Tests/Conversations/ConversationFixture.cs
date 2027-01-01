using EnterpriseRag.Application.Answers;
using EnterpriseRag.Domain.Conversations;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Domain.Identity;
using EnterpriseRag.Domain.Indexing;
using EnterpriseRag.Domain.KnowledgeBases;
using EnterpriseRag.Application.Tests.Answers;

namespace EnterpriseRag.Application.Tests.Conversations;

/// <summary>
/// The Answers arrangement plus a Viewer member (<see cref="Author"/>) who owns <see cref="Conv"/> in <see cref="AnswersFixture.Kb"/>
/// (the knowledge base Owner is <see cref="AnswersFixture.Owner"/>). The signed-in user is the author.
/// </summary>
public class ConversationFixture : AnswersFixture
{
    public readonly User Author;
    public readonly Conversation Conv;

    public ConversationFixture()
    {
        Author = AddMember(Kb, "author@example.com", KnowledgeBaseRole.Viewer);
        Conv = NewConversation(Author, Kb);
        H.SignInAs(Author);
    }

    public Conversation NewConversation(User owner, KnowledgeBase kb, string title = "")
    {
        var conversation = Conversation.Create(kb.Id, owner.Id, H.Clock.UtcNow);
        if (title.Length > 0)
        {
            conversation.Rename(title, H.Clock.UtcNow);
        }

        H.Db.Add(conversation);
        return conversation;
    }

    public ChatMessage AddQuestion(Conversation conversation, string question = "How many days?", DateTime? at = null)
    {
        var message = ChatMessage.CreateUser(conversation.Id, question, "en", at ?? H.Clock.UtcNow);
        H.Db.Add(message);
        return message;
    }

    public ChatMessage AddAnswer(Conversation conversation, string text = "25 days [1].", DateTime? at = null, params MessageSource[] sources)
    {
        var message = ChatMessage.CreateAssistantComplete(conversation.Id, text, "en", false, PromptBuilder.Version, sources, at ?? H.Clock.UtcNow);
        H.Db.Add(message);
        return message;
    }

    public static MessageSource Source(int marker, Document document, int chunkIndex = 0, int? pageStart = 1, int? pageEnd = 2, Guid? versionId = null) =>
        MessageSource.Create(marker, document.Id, versionId ?? document.Versions.First().Id, chunkIndex, pageStart, pageEnd, 0.8f);

    /// <summary>Adds a chunk row under the ACTIVE index configuration, as indexing would have (the heading is document content).</summary>
    public async Task AddChunkRowAsync(Document document, Guid versionId, int chunkIndex, string? heading)
    {
        var index = await Indexes().GetActiveAsync(CancellationToken.None);
        H.Db.Add(DocumentChunk.Create(document.KnowledgeBaseId, document.Id, versionId, index.Id, chunkIndex, 10, null, null, heading, new string('a', 64)));
    }

    public List<string> Messages(Conversation conversation) =>
        H.Db.ChatMessages.Where(m => m.ConversationId == conversation.Id).Select(m => m.Content).ToList();
}
