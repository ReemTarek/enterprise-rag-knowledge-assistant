using EnterpriseRag.Application.Conversations;

namespace EnterpriseRag.Application.Tests.Conversations;

public sealed class ConversationDtoRedactionTests
{
    private const string Secret = "SECRET-MARKER-5d2f";

    private static readonly DateTime Now = new(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void ToString_DoesNotPrintTitleContentOrHeading()
    {
        var source = new MessageSourceDto(1, Guid.NewGuid(), true, Secret, Guid.NewGuid(), 1, 2, 3, Secret, false);
        object[] values =
        [
            new ConversationDto(Guid.NewGuid(), Guid.NewGuid(), Secret, Now, Now, 2),
            new ChatMessageDto(Guid.NewGuid(), "Assistant", Secret, "en", "Complete", false, null, Now, [source]),
            source,
            new RenameConversationCommand(Guid.NewGuid(), Guid.NewGuid(), Secret),
        ];

        foreach (var value in values)
        {
            Assert.DoesNotContain(Secret, value.ToString(), StringComparison.Ordinal);
            Assert.DoesNotContain(Secret, $"{value}", StringComparison.Ordinal);
        }
    }

    [Fact]
    public void ToString_KeepsTheIdsAndCountsUseful()
    {
        var id = Guid.NewGuid();

        Assert.Contains(id.ToString(), new ConversationDto(id, Guid.NewGuid(), "t", Now, Now, 7).ToString());
        Assert.Contains("7", new ConversationDto(id, Guid.NewGuid(), "t", Now, Now, 7).ToString());
    }

    [Fact]
    public void RequestRecordsWithoutText_PrintOnlyIds()
    {
        var kb = Guid.NewGuid();
        Assert.Contains(kb.ToString(), new CreateConversationCommand(kb).ToString());
        Assert.Contains(kb.ToString(), new ListConversationsQuery(kb, 1, 20).ToString());
    }
}
