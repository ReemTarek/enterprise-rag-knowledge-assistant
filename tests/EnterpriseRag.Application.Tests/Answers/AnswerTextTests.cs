using EnterpriseRag.Application.Answers;

namespace EnterpriseRag.Application.Tests.Answers;

public sealed class AnswerTextTests
{
    [Theory]
    [InlineData("NO_ANSWER", true)]
    [InlineData("  \n NO_ANSWER", true)]
    [InlineData("NO_ANSWER [1]", true)]
    [InlineData("NO_ANSWER: لا توجد معلومات", true)]
    [InlineData("NO_ANSWER.", true)]
    [InlineData("NO_ANSWER\nmore text", true)] // decided: the sentinel wins over trailing text
    [InlineData("no_answer", false)]
    [InlineData("No_Answer", false)]
    [InlineData("NO_ANSWERING", false)]
    [InlineData("NO_ANSWER2", false)]
    [InlineData("NO_ANSWER_", false)]
    [InlineData("NO_ANSWERü", false)]
    [InlineData("NO_ANSWER\u0627", false)]
    [InlineData("NO_ANS", false)]
    [InlineData("The policy says NO_ANSWER", false)]
    [InlineData("", false)]
    [InlineData("\u200BNO_ANSWER", true)] // zero-width space
    [InlineData("\uFEFFNO_ANSWER", true)] // byte order mark
    [InlineData("\u200E\u200F NO_ANSWER\n", true)] // direction marks
    [InlineData(" \u200B\uFEFF\u200E NO_ANSWER: no", true)]
    [InlineData("\u200BNO_ANS", false)]
    [InlineData("\u200BThe answer is NO_ANSWER", false)]
    [InlineData("NO_ANSWER\u0301", false)] // a combining acute accent continues the word
    [InlineData("NO_ANSWER\u20DD", false)] // an enclosing mark too
    [InlineData("NO_ANSWER\uFE0F", false)] // variation selector
    [InlineData("NO_ANSWER\U0001D400", false)] // an astral letter (mathematical bold A) continues the word
    [InlineData("NO_ANSWER\U0001F600", true)] // an emoji does not: it is punctuation-like
    [InlineData("NO_ANSWER\u2728 done", true)]
    [InlineData("NO_ANSWER\u200B", true)] // an invisible mark after the word ends it
    public void IsNoAnswer_IsCaseSensitive_AndRequiresAWholeWord(string reply, bool expected)
    {
        Assert.Equal(expected, AnswerText.IsNoAnswer(reply));
    }
}
