using EnterpriseRag.Application.Answers;

namespace EnterpriseRag.Application.Tests.Answers;

/// <summary>
/// A record prints all of its members in <c>ToString()</c>, and the framework formats action arguments through it at Trace. Any DTO that
/// carries question, answer or document text must not print it.
/// </summary>
public sealed class AnswerDtoRedactionTests
{
    private const string Marker = "UNIQUE-TEXT-MARKER-7f3";

    [Fact]
    public void Command_ToString_DoesNotPrintTheQuestion()
    {
        Assert.DoesNotContain(Marker, new AnswerQuestionCommand(Guid.NewGuid(), Marker).ToString());
    }

    [Fact]
    public void Answer_ToString_DoesNotPrintTheAnswerOrTheTitles()
    {
        var citation = new CitationDto(1, Guid.NewGuid(), Marker, Guid.NewGuid(), 1, null, null, Marker, Guid.NewGuid(), 0.9f);
        var answer = new AnswerDto(Marker, "en", false, [citation]);

        Assert.DoesNotContain(Marker, answer.ToString());
        Assert.DoesNotContain(Marker, citation.ToString());
    }
}
