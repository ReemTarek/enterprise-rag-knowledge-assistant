using EnterpriseRag.Domain.Conversations;

namespace EnterpriseRag.Domain.Tests.Conversations;

public sealed class ConversationTitleTests
{
    [Fact]
    public void ConversationTitle_Derive_ShortQuestion_IsUnchanged()
    {
        Assert.Equal("How many vacation days do I get?", ConversationTitle.Derive("How many vacation days do I get?"));
        Assert.Equal(new string('a', 60), ConversationTitle.Derive(new string('a', 60)));
    }

    [Fact]
    public void ConversationTitle_Derive_LongQuestion_CutsAtTheLastWordBoundaryWithin60()
    {
        var question = "How many vacation days does a new full time employee get during the first year of work?";

        var title = ConversationTitle.Derive(question);

        Assert.Equal("How many vacation days does a new full time employee get", title);
        Assert.True(title.Length <= 60);
        Assert.StartsWith(title, question, StringComparison.Ordinal);
        Assert.DoesNotContain("...", title, StringComparison.Ordinal);
        Assert.DoesNotContain("\u2026", title, StringComparison.Ordinal); // no ellipsis
    }

    [Fact]
    public void ConversationTitle_Derive_WordEndingExactlyAt60_IsKeptWhole()
    {
        var question = new string('a', 59) + " tail words";

        Assert.Equal(new string('a', 59), ConversationTitle.Derive(question));
        var exact = new string('a', 55) + " abcd efgh";

        Assert.Equal(new string('a', 55) + " abcd", ConversationTitle.Derive(exact));
    }

    [Fact]
    public void ConversationTitle_Derive_NoWhitespace_HardCutsWithoutSplittingASurrogatePair()
    {
        var question = new string('a', 59) + "\U0001F600" + new string('b', 20); // the emoji is two chars at index 59 and 60

        var title = ConversationTitle.Derive(question);

        Assert.Equal(new string('a', 59), title);
        Assert.False(char.IsHighSurrogate(title[^1]));
        var plain = ConversationTitle.Derive(new string('x', 100));
        Assert.Equal(new string('x', 60), plain);
    }

    [Fact]
    public void ConversationTitle_Derive_ArabicQuestion_CutsAtASpace()
    {
        var question = "كم يوم إجازة سنوية يحصل عليه الموظف الجديد الذي يعمل بدوام كامل خلال السنة الأولى من العمل؟";

        var title = ConversationTitle.Derive(question);

        Assert.True(title.Length <= 60);
        Assert.StartsWith(title, question, StringComparison.Ordinal);
        Assert.Equal(' ', question[title.Length]); // the cut falls on a space, not inside a word
        Assert.False(title.EndsWith(' '));
    }

    [Fact]
    public void ConversationTitle_Derive_CollapsesNewlinesAndSpaces()
    {
        Assert.Equal("a b c d", ConversationTitle.Derive("  a \n\n b\t\tc   \r\n d  "));
    }

    [Fact]
    public void ConversationTitle_Derive_Blank_IsEmpty()
    {
        Assert.Equal(string.Empty, ConversationTitle.Derive("  \n\t "));
    }
}
