using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Answers;

namespace EnterpriseRag.Application.Tests.Answers;

public sealed class AnswerPreparerTests : AnswersFixture
{
    private AnswerPreparer Preparer(PromptBuilder? prompts = null) => new(Retrieval(), prompts ?? new PromptBuilder(), Rag);

    [Fact]
    public async Task Prepare_NoChunkPassesThreshold_ReturnsNullRequest()
    {
        await IndexAsync(Kb.Id, "Leave policy", "Employees have 25 vacation days per year.");

        var prepared = await Preparer().PrepareAsync(Kb.Id, "zebra quantum harbour", CancellationToken.None);

        Assert.Null(prepared.Request);
        Assert.Empty(prepared.Chunks);
        Assert.Equal("en", prepared.Language);
    }

    [Fact]
    public async Task Prepare_BuildsTheSameRequestTheStatelessHandlerSends()
    {
        await IndexAsync(Kb.Id, "Leave policy", "Employees have 25 vacation days per year and every day counts.");
        Rag.MaxAnswerTokens = 321;
        Chat.Handler = _ => "You have 25 days [1].";
        const string question = "How many vacation days do employees have?";

        var prepared = await Preparer(new PromptBuilder(() => "FIXEDTOKEN")).PrepareAsync(Kb.Id, question, CancellationToken.None);
        await Answers(new PromptBuilder(() => "FIXEDTOKEN")).HandleAsync(new(Kb.Id, question), CancellationToken.None);

        var sent = Assert.Single(Chat.Requests);
        Assert.NotNull(prepared.Request);
        Assert.Equal(321, prepared.Request.MaxOutputTokens);
        Assert.Equal(sent.MaxOutputTokens, prepared.Request.MaxOutputTokens);
        Assert.Equal(sent.Messages.Select(m => (m.Role, m.Content)), prepared.Request.Messages.Select(m => (m.Role, m.Content)));
        Assert.Single(prepared.Chunks);
    }

    [Fact]
    public async Task Prepare_DetectsTheQuestionLanguage()
    {
        await IndexAsync(Kb.Id, "Urlaub", "Mitarbeiter haben 25 Urlaubstage pro Jahr");

        var prepared = await Preparer().PrepareAsync(Kb.Id, "Wie viele Urlaubstage haben Mitarbeiter pro Jahr?", CancellationToken.None);

        Assert.Equal("de", prepared.Language);
    }
}
