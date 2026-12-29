using EnterpriseRag.API.Auth;
using EnterpriseRag.API.Contracts;
using EnterpriseRag.Application.Answers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace EnterpriseRag.API.Controllers;

/// <summary>
/// Grounded answers from one knowledge base (authenticated via the fallback policy). Membership comes from SQL on every request and
/// is decided by the handler through <c>IAccessPolicy</c> (Viewer and above; a non-member, an admin who is not a member and a missing
/// or deleted knowledge base all get the same 404). The controller only translates HTTP; the client never sends vector filters.
/// </summary>
[ApiController]
[Route("api/knowledge-bases/{knowledgeBaseId:guid}/answer")]
public sealed class AnswersController : ControllerBase
{
    /// <summary>A question is at most 2000 characters (about 12 KB of escaped JSON); anything near this limit is not a question.</summary>
    public const int MaxBodyBytes = 32 * 1024;

    /// <summary>
    /// Answers the question from the documents of the knowledge base, with citations; or "insufficient information" (200,
    /// <c>insufficientInformation: true</c>) when nothing relevant is indexed. 400 invalid question; 404 not a member or no such
    /// knowledge base; 413 body too large; 415 not JSON; 429 over the per-user limit; 503 Ollama, Qdrant or SQL unavailable,
    /// the chat queue is full, or the index does not match the configured embedding model (stable <c>code</c>, never internals).
    /// </summary>
    [ProducesResponseType(typeof(AnswerDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status413PayloadTooLarge)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status415UnsupportedMediaType)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status429TooManyRequests)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status503ServiceUnavailable)]
    [HttpPost]
    [Consumes("application/json")]
    [RequestSizeLimit(MaxBodyBytes)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [EnableRateLimiting(AuthenticationSetup.AnswerRateLimitPolicy)]
    public async Task<ActionResult<AnswerDto>> Answer(
        Guid knowledgeBaseId, [FromBody] AnswerRequest request, [FromServices] AnswerQuestionHandler handler, CancellationToken ct) =>
        Ok(await handler.HandleAsync(new AnswerQuestionCommand(knowledgeBaseId, request.Question ?? string.Empty), ct));
}
