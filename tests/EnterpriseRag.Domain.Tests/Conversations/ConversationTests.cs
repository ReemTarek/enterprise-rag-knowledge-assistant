using EnterpriseRag.Domain.Common;
using EnterpriseRag.Domain.Conversations;

namespace EnterpriseRag.Domain.Tests.Conversations;

public sealed class ConversationTests
{
    private static readonly DateTime Now = new(2027, 1, 1, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Conversation_Create_StartsWithAnEmptyTitleAndTheOwnerAndKnowledgeBase()
    {
        var kb = Guid.NewGuid();
        var owner = Guid.NewGuid();

        var conversation = Conversation.Create(kb, owner, Now);

        Assert.Equal((kb, owner, string.Empty, Now, Now), (conversation.KnowledgeBaseId, conversation.OwnerUserId, conversation.Title, conversation.CreatedAt, conversation.UpdatedAt));
        Assert.NotEqual(Guid.Empty, conversation.Id);
    }

    [Theory]
    [InlineData("Vacation", "Vacation")]
    [InlineData("  padded \n", "padded")]
    public void Conversation_Rename_Trims(string input, string expected)
    {
        var conversation = Conversation.Create(Guid.NewGuid(), Guid.NewGuid(), Now);
        var later = Now.AddMinutes(5);

        conversation.Rename(input, later);

        Assert.Equal(expected, conversation.Title);
        Assert.Equal(later, conversation.UpdatedAt);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\n\t")]
    public void Conversation_Rename_RejectsBlank(string title)
    {
        var conversation = Conversation.Create(Guid.NewGuid(), Guid.NewGuid(), Now);

        Assert.Throws<DomainException>(() => conversation.Rename(title, Now));
        Assert.Equal(string.Empty, conversation.Title);
    }

    [Fact]
    public void Conversation_Rename_Accepts120AndRejects121Chars()
    {
        var conversation = Conversation.Create(Guid.NewGuid(), Guid.NewGuid(), Now);

        conversation.Rename(new string('t', 120), Now);
        Assert.Equal(120, conversation.Title.Length);

        Assert.Throws<DomainException>(() => conversation.Rename(new string('t', 121), Now));
        Assert.Equal(120, conversation.Title.Length);
        conversation.Rename(" " + new string('t', 120) + " ", Now); // trimmed first
    }

    [Fact]
    public void Conversation_SetTitleFromFirstQuestion_OnlyWhileTitleIsEmpty()
    {
        var conversation = Conversation.Create(Guid.NewGuid(), Guid.NewGuid(), Now);

        conversation.SetTitleFromFirstQuestion("First question about vacation", Now);
        conversation.SetTitleFromFirstQuestion("A second question", Now.AddMinutes(1));

        Assert.Equal("First question about vacation", conversation.Title);

        var renamed = Conversation.Create(Guid.NewGuid(), Guid.NewGuid(), Now);
        renamed.Rename("Mine", Now);
        renamed.SetTitleFromFirstQuestion("Something else", Now);
        Assert.Equal("Mine", renamed.Title);
    }

    [Fact]
    public void Conversation_Touch_MovesUpdatedAtForwardOnly()
    {
        var conversation = Conversation.Create(Guid.NewGuid(), Guid.NewGuid(), Now);

        conversation.Touch(Now.AddMinutes(3));
        conversation.Touch(Now.AddMinutes(1));

        Assert.Equal(Now.AddMinutes(3), conversation.UpdatedAt);
    }

    [Fact]
    public void Conversation_Create_RequiresUtc()
    {
        Assert.Throws<DomainException>(() => Conversation.Create(Guid.NewGuid(), Guid.NewGuid(), new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Local)));
    }
}
