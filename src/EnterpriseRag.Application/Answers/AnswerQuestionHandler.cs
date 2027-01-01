using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Security;
using EnterpriseRag.Domain.KnowledgeBases;
using EnterpriseRag.Shared.Options;
using FluentValidation;

namespace EnterpriseRag.Application.Answers;

public sealed class AnswerQuestionValidator : AbstractValidator<AnswerQuestionCommand>
{
    public AnswerQuestionValidator(int maxQuestionChars)
    {
        // The messages never repeat the question (it is user text and must not travel into problem bodies or logs).
        RuleFor(c => c.Question)
            .Must(q => !string.IsNullOrWhiteSpace(q)).WithMessage("A question is required.")
            .Must(q => string.IsNullOrWhiteSpace(q) || q.Trim().Length <= maxQuestionChars)
            .WithMessage($"The question must be at most {maxQuestionChars} characters.");
    }
}

/// <summary>
/// Answers one question from one knowledge base. Order: authorization first (a non-member gets the same not-found as a missing
/// knowledge base, whatever the question), then validation, then retrieval (SQL-validated chunks only). No chunk means an
/// "insufficient information" answer WITHOUT a chat call. Otherwise one chat call; markers <c>[n]</c> in the reply that do not map to
/// a chunk of the prompt are stripped, citations are kept only for markers that remain, and a reply without any valid citation is
/// treated as insufficient information (the model's text is discarded: an uncited statement is not a grounded answer). A reply that begins with
/// the <c>NO_ANSWER</c> sentinel (prompt <c>answer-v2</c>) is insufficient information whatever follows it. Both rules live in <see cref="AnswerText"/>. Audit entries
/// carry ids, counts, flags and the language code only, never the question, the answer or a chunk.
/// </summary>
public sealed class AnswerQuestionHandler(
    IAccessPolicy policy,
    RetrievalService retrieval,
    PromptBuilder prompts,
    IChatCompletionService chat,
    RagOptions rag,
    IAuditLogger audit)
{
    public async Task<AnswerDto> HandleAsync(AnswerQuestionCommand command, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(command);
        await policy.RequireKnowledgeBaseAsync(command.KnowledgeBaseId, KnowledgeBaseRole.Viewer, ct);
        await new AnswerQuestionValidator(rag.MaxQuestionChars).ValidateAndThrowAsync(command, ct);

        var question = command.Question.Trim();
        var language = QuestionLanguage.Detect(question);
        var kbId = command.KnowledgeBaseId.ToString();
        await audit.LogAsync(AuditActions.QuestionAsked, AuditTargets.KnowledgeBase, kbId,
            new { KnowledgeBaseId = command.KnowledgeBaseId, QuestionLength = question.Length }, ct);

        var prepared = await new AnswerPreparer(retrieval, prompts, rag).PrepareAsync(command.KnowledgeBaseId, question, ct);
        if (prepared.Request is null)
        {
            return await FinishAsync(command.KnowledgeBaseId, language, 0, Insufficient(language), ct);
        }

        var reply = await chat.CompleteAsync(prepared.Request, ct);
        var answer = AnswerText.Finalize(reply.Text ?? string.Empty, prepared.Chunks, language);
        return await FinishAsync(command.KnowledgeBaseId, language, prepared.Chunks.Count, answer, ct);
    }

    private async Task<AnswerDto> FinishAsync(Guid kbId, string language, int chunkCount, AnswerDto answer, CancellationToken ct)
    {
        await audit.LogAsync(AuditActions.AnswerProduced, AuditTargets.KnowledgeBase, kbId.ToString(),
            new
            {
                KnowledgeBaseId = kbId,
                Chunks = chunkCount,
                Citations = answer.Citations.Count,
                Insufficient = answer.InsufficientInformation,
                Language = language,
            }, ct);
        return answer;
    }

    private static AnswerDto Insufficient(string language) => new(InsufficientText(language), language, true, []);

    public static string InsufficientText(string language) => AnswerText.InsufficientText(language);
}
