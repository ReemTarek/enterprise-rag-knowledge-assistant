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
    public void IsNoAnswer_IsCaseSensitive_AndRequiresAWholeWord(string reply, bool expected)
    {
        Assert.Equal(expected, AnswerText.IsNoAnswer(reply));
    }
}
