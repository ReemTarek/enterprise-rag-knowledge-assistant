using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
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
/// treated as insufficient information (the model's text is discarded: an uncited statement is not a grounded answer). Audit entries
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
    private static readonly Regex MarkerGroup = new(
        @"(?<space>[ \t]*)\[\s*(?<nums>\d{1,6}(?:\s*[,;،]\s*\d{1,6})*)\s*\]", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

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

        var retrieved = await retrieval.RetrieveAsync(command.KnowledgeBaseId, question, ct);
        var chunks = prompts.FitToBudget(retrieved, rag.MaxContextTokens);
        if (chunks.Count == 0)
        {
            return await FinishAsync(command.KnowledgeBaseId, language, 0, Insufficient(language), ct);
        }

        var reply = await chat.CompleteAsync(prompts.Build(question, language, chunks, rag.MaxContextTokens), ct);
        var (text, markers) = SanitizeMarkers(reply.Text ?? string.Empty, chunks.Count);
        if (markers.Count == 0)
        {
            return await FinishAsync(command.KnowledgeBaseId, language, chunks.Count, Insufficient(language), ct);
        }

        var citations = markers
            .Select(n => chunks[n - 1] is var c
                ? new CitationDto(n, c.DocumentId, c.DocumentTitle, c.VersionId, c.VersionNumber, c.PageStart, c.PageEnd, c.Heading, c.ChunkId, c.Score)
                : null!)
            .ToList();
        return await FinishAsync(command.KnowledgeBaseId, language, chunks.Count, new AnswerDto(text.Trim(), language, false, citations), ct);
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

    /// <summary>Keeps only markers that exist (1..count); a bracket that holds several numbers is rewritten as adjacent single markers.</summary>
    private static (string Text, List<int> Markers) SanitizeMarkers(string text, int count)
    {
        var found = new SortedSet<int>();
        var cleaned = MarkerGroup.Replace(text, match =>
        {
            var valid = match.Groups["nums"].Value
                .Split([',', ';', '،'], StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
                .Select(n => int.Parse(n, CultureInfo.InvariantCulture))
                .Where(n => n >= 1 && n <= count)
                .Distinct()
                .ToList();
            if (valid.Count == 0)
            {
                return string.Empty; // an invented source: the marker goes, together with the space in front of it
            }

            foreach (var n in valid)
            {
                found.Add(n);
            }

            var rebuilt = new StringBuilder(match.Groups["space"].Value);
            foreach (var n in valid)
            {
                rebuilt.Append('[').Append(n.ToString(CultureInfo.InvariantCulture)).Append(']');
            }

            return rebuilt.ToString();
        });
        return (cleaned, found.ToList());
    }

    public static string InsufficientText(string language) => language switch
    {
        "ar" => "لا تتوفر معلومات كافية في المستندات المتاحة للإجابة عن هذا السؤال.",
        "de" => "Die verfügbaren Dokumente enthalten nicht genügend Informationen, um diese Frage zu beantworten.",
        _ => "There is not enough information in the available documents to answer this question.",
    };
}
