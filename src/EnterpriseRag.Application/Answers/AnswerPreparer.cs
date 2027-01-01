using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Application.Answers;

/// <summary>
/// What is known once the question has been retrieved: its language, the chunks that fit the context budget (marker n is chunk n) and the
/// chat request. <see cref="Request"/> is null when no chunk fits: the caller answers "insufficient information" without a chat call.
/// <c>ToString</c> is redacted (the request carries the question and the chunks).
/// </summary>
public sealed record PreparedAnswer(string Language, IReadOnlyList<RetrievedChunk> Chunks, ChatCompletionRequest? Request)
{
    public override string ToString() => $"{nameof(PreparedAnswer)} {{ Language = {Language}, Chunks = {Chunks.Count}, HasRequest = {Request is not null} }}";
}

/// <summary>
/// The retrieval and prompt half of answering, shared by the stateless <c>/answer</c> route and the conversation stream so both send the
/// same request. It does no access check and no validation: callers do that first.
/// </summary>
public sealed class AnswerPreparer(RetrievalService retrieval, PromptBuilder prompts, RagOptions rag)
{
    public async Task<PreparedAnswer> PrepareAsync(Guid knowledgeBaseId, string question, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(question);
        var language = QuestionLanguage.Detect(question);
        var retrieved = await retrieval.RetrieveAsync(knowledgeBaseId, question, ct);
        var chunks = prompts.FitToBudget(retrieved, rag.MaxContextTokens);
        if (chunks.Count == 0)
        {
            return new PreparedAnswer(language, chunks, null);
        }

        var request = prompts.Build(question, language, chunks, rag.MaxContextTokens) with { MaxOutputTokens = rag.MaxAnswerTokens };
        return new PreparedAnswer(language, chunks, request);
    }
}
