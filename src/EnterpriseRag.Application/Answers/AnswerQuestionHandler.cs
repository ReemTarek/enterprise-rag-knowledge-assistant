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
    // Digits accepted inside a marker: ASCII, Arabic-Indic (U+0660-0669), Eastern Arabic-Indic/Persian (U+06F0-06F9) and fullwidth
    // (U+FF10-FF19). A model answering in Arabic may write the marker in its own digits; those map to their ASCII value so the citation
    // survives. Digits of any other script are NOT markers (the bracket stays plain text). Explicit ranges instead of \d: \d matches every
    // Unicode digit and int.Parse then throws. The run length is unbounded here and capped in ParseMarker (a number that long is not a marker).
    private const string Digit = @"[0-9\u0660-\u0669\u06F0-\u06F9\uFF10-\uFF19]";

    private const int MaxMarkerDigits = 6;

    private static readonly Regex MarkerGroup = new(
        @"(?<space>[ \t]*)\[\s*(?<nums>" + Digit + "+(?:\\s*[,;،]\\s*" + Digit + @"+)*)\s*\]", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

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

        var request = prompts.Build(question, language, chunks, rag.MaxContextTokens) with { MaxOutputTokens = rag.MaxAnswerTokens };
        var reply = await chat.CompleteAsync(request, ct);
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
                .Select(ParseMarker)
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

    /// <summary>The marker number of a run of accepted digits, or 0 (never a valid marker) when it is longer than <see cref="MaxMarkerDigits"/>.</summary>
    private static int ParseMarker(string digits)
    {
        if (digits.Length > MaxMarkerDigits)
        {
            return 0;
        }

        var value = 0;
        foreach (var c in digits)
        {
            var digit = c switch
            {
                >= '0' and <= '9' => c - '0',
                >= '\u0660' and <= '\u0669' => c - '\u0660',
                >= '\u06F0' and <= '\u06F9' => c - '\u06F0',
                >= '\uFF10' and <= '\uFF19' => c - '\uFF10',
                _ => 0,
            };
            value = (value * 10) + digit;
        }

        return value;
    }

    public static string InsufficientText(string language) => language switch
    {
        "ar" => "لا تتوفر معلومات كافية في المستندات المتاحة للإجابة عن هذا السؤال.",
        "de" => "Die verfügbaren Dokumente enthalten nicht genügend Informationen, um diese Frage zu beantworten.",
        _ => "There is not enough information in the available documents to answer this question.",
    };
}
