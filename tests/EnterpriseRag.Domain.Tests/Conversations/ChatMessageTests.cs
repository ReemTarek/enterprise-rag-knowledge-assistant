using EnterpriseRag.Domain.Common;
using EnterpriseRag.Domain.Conversations;

namespace EnterpriseRag.Domain.Tests.Conversations;

public sealed class ChatMessageTests
{
    private static readonly DateTime Now = new(2027, 1, 1, 10, 0, 0, DateTimeKind.Utc);
    private static readonly Guid ConversationId = Guid.NewGuid();

    private static MessageSource Source(int marker) => MessageSource.Create(marker, Guid.NewGuid(), Guid.NewGuid(), 2, 1, 2, 0.8f);

    [Fact]
    public void ChatMessage_CreateUser_IsCompleteWithTheQuestion()
    {
        var message = ChatMessage.CreateUser(ConversationId, "How many days?", "en", Now);

        Assert.Equal((ChatRole.User, ChatMessageStatus.Complete, "How many days?", "en", false), (message.Role, message.Status, message.Content, message.Language, message.InsufficientInformation));
        Assert.Null(message.PromptVersion);
        Assert.Null(message.FailureCode);
        Assert.Empty(message.Sources);
    }

    [Fact]
    public void ChatMessage_CreateAssistantComplete_KeepsTextAndSourcesWithTheirMessageId()
    {
        var message = ChatMessage.CreateAssistantComplete(ConversationId, "25 days [1][2].", "en", false, "answer-v2", [Source(1), Source(2)], Now);

        Assert.Equal(ChatMessageStatus.Complete, message.Status);
        Assert.Equal([1, 2], message.Sources.Select(s => s.Marker).Order());
        Assert.All(message.Sources, s => Assert.Equal(message.Id, s.MessageId));
        Assert.Equal("answer-v2", message.PromptVersion);
    }

    [Fact]
    public void ChatMessage_Complete_RequiresContent_AndInsufficientHasNoSources()
    {
        Assert.Throws<DomainException>(() => ChatMessage.CreateAssistantComplete(ConversationId, " ", "en", false, "answer-v2", [], Now));
        Assert.Throws<DomainException>(() => ChatMessage.CreateAssistantComplete(ConversationId, "text", "en", true, "answer-v2", [Source(1)], Now));
        var insufficient = ChatMessage.CreateAssistantComplete(ConversationId, "Not enough information.", "en", true, "answer-v2", [], Now);
        Assert.True(insufficient.InsufficientInformation);
    }

    [Fact]
    public void ChatMessage_Cancelled_HasEmptyContentAndNoSources()
    {
        var message = ChatMessage.CreateAssistantCancelled(ConversationId, "ar", "answer-v2", Now);

        Assert.Equal((ChatRole.Assistant, ChatMessageStatus.Cancelled, string.Empty, "ar"), (message.Role, message.Status, message.Content, message.Language));
        Assert.Empty(message.Sources);
        Assert.False(message.InsufficientInformation);
        Assert.Null(message.FailureCode);
    }

    [Fact]
    public void ChatMessage_Failed_RequiresAStableCode()
    {
        var message = ChatMessage.CreateAssistantFailed(ConversationId, "de", "answer-v2", "chat_unavailable", Now);

        Assert.Equal((ChatMessageStatus.Failed, string.Empty, "chat_unavailable"), (message.Status, message.Content, message.FailureCode));
        Assert.Empty(message.Sources);
        foreach (var bad in new[] { "", " ", "Has Space", "Upper", "a-b", new string('a', 65), "secret text: question?" })
        {
            Assert.Throws<DomainException>(() => ChatMessage.CreateAssistantFailed(ConversationId, "de", "answer-v2", bad, Now));
        }
    }

    [Theory]
    [InlineData("fr")]
    [InlineData("")]
    [InlineData("EN")]
    public void ChatMessage_Language_MustBeArDeOrEn(string language)
    {
        Assert.Throws<DomainException>(() => ChatMessage.CreateUser(ConversationId, "q", language, Now));
    }

    [Fact]
    public void MessageSource_Create_ValidatesItsFields_AndDuplicateMarkersAreRejected()
    {
        Assert.Throws<DomainException>(() => MessageSource.Create(0, Guid.NewGuid(), Guid.NewGuid(), 0, null, null, 0.5f));
        Assert.Throws<DomainException>(() => MessageSource.Create(1, Guid.NewGuid(), Guid.NewGuid(), -1, null, null, 0.5f));
        Assert.Throws<DomainException>(() => MessageSource.Create(1, Guid.NewGuid(), Guid.NewGuid(), 0, 3, 2, 0.5f));
        Assert.Throws<DomainException>(() => MessageSource.Create(1, Guid.NewGuid(), Guid.NewGuid(), 0, null, null, float.NaN));
        Assert.Throws<DomainException>(() => ChatMessage.CreateAssistantComplete(ConversationId, "x [1]", "en", false, "answer-v2", [Source(1), Source(1)], Now));
    }

    [Fact]
    public void MessageSource_HasNoTitleHeadingOrTextMembers()
    {
        var names = typeof(MessageSource).GetProperties().Select(p => p.Name).Order().ToList();

        Assert.Equal(["ChunkIndex", "DocumentId", "Marker", "MessageId", "PageEnd", "PageStart", "Score", "VersionId"], names);
    }
}
