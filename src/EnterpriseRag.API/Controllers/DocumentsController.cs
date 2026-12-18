using EnterpriseRag.API.Auth;
using EnterpriseRag.API.Contracts;
using EnterpriseRag.API.Http;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Documents;
using EnterpriseRag.Application.Security;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Domain.KnowledgeBases;
using EnterpriseRag.Shared.Options;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;

namespace EnterpriseRag.API.Controllers;

/// <summary>
/// Documents of a knowledge base (authenticated via the fallback policy). Authorization is decided by the handlers through
/// <c>IAccessPolicy</c>: non-members get 404, members below the required role 403 (Viewer: list, details, download;
/// Editor and Owner: upload, replace, rename, delete). The controller only translates HTTP.
/// </summary>
[ApiController]
[Route("api/knowledge-bases/{knowledgeBaseId:guid}/documents")]
public sealed class DocumentsController : ControllerBase
{
    /// <summary>
    /// Streams a <c>multipart/form-data</c> body (optional <c>title</c> field BEFORE the single <c>file</c> part) straight
    /// into storage. 201 + <c>Location</c> + <c>ETag</c>; 400 invalid request; 409 duplicate content (with
    /// <c>existingDocumentId</c>); 413 too large; 415 wrong media type, extension or content; 422 empty or corrupt file.
    /// </summary>
    [ProducesResponseType(typeof(DocumentDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status413PayloadTooLarge)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status415UnsupportedMediaType)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status429TooManyRequests)]
    [HttpPost]
    [DisableFormValueModelBinding]
    [EnableRateLimiting(AuthenticationSetup.UploadRateLimitPolicy)]
    public async Task<ActionResult<DocumentDto>> Upload(
        Guid knowledgeBaseId, [FromServices] UploadDocumentHandler handler, [FromServices] StorageOptions storage, CancellationToken ct)
    {
        var dto = await MultipartUpload.ReadFileAsync(Request, storage,
            (title, fileName, body) => handler.HandleAsync(new UploadDocumentCommand(knowledgeBaseId, fileName, body, title), ct), ct);
        SetETag(dto);
        return CreatedAtAction(nameof(Get), new { knowledgeBaseId, documentId = dto.Id }, dto);
    }

    /// <summary>Live documents, most recently updated first; <c>status</c> filters on the document status; failed first uploads are hidden unless <c>includeFailed</c>.</summary>
    [ProducesResponseType(typeof(DocumentListResult), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [HttpGet]
    public async Task<ActionResult<DocumentListResult>> List(
        Guid knowledgeBaseId, [FromServices] ListDocumentsHandler handler, CancellationToken ct,
        [FromQuery] int page = 1, [FromQuery] int pageSize = 20, [FromQuery] DocumentVersionStatus? status = null,
        [FromQuery] bool includeFailed = false)
    {
        if (status is { } value && !Enum.IsDefined(value))
        {
            ModelState.AddModelError(nameof(status), "Unknown document status.");
            return ValidationProblem(ModelState);
        }

        return Ok(await handler.HandleAsync(new ListDocumentsQuery(knowledgeBaseId, page, pageSize, status, includeFailed), ct));
    }

    [ProducesResponseType(typeof(DocumentDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [HttpGet("{documentId:guid}")]
    public async Task<ActionResult<DocumentDto>> Get(
        Guid knowledgeBaseId, Guid documentId, [FromServices] GetDocumentHandler handler, CancellationToken ct)
    {
        var dto = await handler.HandleAsync(new GetDocumentQuery(knowledgeBaseId, documentId), ct);
        SetETag(dto);
        return Ok(dto);
    }

    /// <summary>Uploads a new version (same body rules and errors as the upload). 201 with the updated document.</summary>
    [ProducesResponseType(typeof(DocumentDto), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status413PayloadTooLarge)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status415UnsupportedMediaType)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status429TooManyRequests)]
    [HttpPost("{documentId:guid}/versions")]
    [DisableFormValueModelBinding]
    [EnableRateLimiting(AuthenticationSetup.UploadRateLimitPolicy)]
    public async Task<ActionResult<DocumentDto>> Replace(
        Guid knowledgeBaseId, Guid documentId, [FromServices] ReplaceDocumentVersionHandler handler,
        [FromServices] StorageOptions storage, CancellationToken ct)
    {
        var dto = await MultipartUpload.ReadFileAsync(Request, storage,
            (_, fileName, body) => handler.HandleAsync(new ReplaceDocumentVersionCommand(knowledgeBaseId, documentId, fileName, body), ct), ct);
        SetETag(dto);
        return CreatedAtAction(nameof(Get), new { knowledgeBaseId, documentId = dto.Id }, dto);
    }

    /// <summary>
    /// The file of one version, streamed through the API (authorization applies to every byte). Always an attachment,
    /// <c>nosniff</c>, never cached; the content type is the one detected on upload, never the client's.
    /// </summary>
    [ProducesResponseType(StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [HttpGet("{documentId:guid}/versions/{versionId:guid}/content")]
    public async Task<IActionResult> Download(
        Guid knowledgeBaseId, Guid documentId, Guid versionId, [FromServices] DownloadDocumentVersionHandler handler, CancellationToken ct)
    {
        var file = await handler.HandleAsync(new DownloadDocumentVersionQuery(knowledgeBaseId, documentId, versionId), ct);
        Response.Headers.ContentDisposition = ContentDispositionHeader.Attachment(file.FileName);
        Response.Headers.XContentTypeOptions = "nosniff";
        Response.Headers.CacheControl = "no-store";
        Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        if (file.Size is { } size)
        {
            Response.ContentLength = size;
        }

        return new FileStreamResult(file.Content, file.ContentType);
    }

    /// <summary>Requires <c>If-Match</c> with the document's current ETag: missing 428, malformed 400, stale 412. The role check (404/403) comes first.</summary>
    [ProducesResponseType(typeof(DocumentDto), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status412PreconditionFailed)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status428PreconditionRequired)]
    [HttpPatch("{documentId:guid}")]
    public async Task<ActionResult<DocumentDto>> Rename(
        Guid knowledgeBaseId, Guid documentId, RenameDocumentRequest request, [FromServices] RenameDocumentHandler handler,
        [FromServices] IAccessPolicy policy, CancellationToken ct)
    {
        var ifMatch = RowVersionETag.TryReadIfMatch(Request, out var rowVersion);
        if (ifMatch != RowVersionETag.IfMatchResult.Valid)
        {
            // Authorization before the precondition: a non-member must see the same 404 (and a viewer the 403) as for any
            // other request, never a 428/400 that would confirm the knowledge base exists.
            await policy.RequireKnowledgeBaseAsync(knowledgeBaseId, KnowledgeBaseRole.Editor, ct);
        }

        switch (ifMatch)
        {
            case RowVersionETag.IfMatchResult.Missing:
                return Problem(
                    statusCode: StatusCodes.Status428PreconditionRequired,
                    title: "Precondition Required",
                    detail: "An If-Match header carrying the document's ETag is required.");
            case RowVersionETag.IfMatchResult.Invalid:
                return Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "Bad Request",
                    detail: "The If-Match header must be a single strong ETag previously returned by the API.");
        }

        var dto = await handler.HandleAsync(new RenameDocumentCommand(knowledgeBaseId, documentId, request.Title, rowVersion), ct);
        SetETag(dto);
        return Ok(dto);
    }

    /// <summary>Soft delete: the document disappears immediately; files are purged after the grace window.</summary>
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status403Forbidden)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status404NotFound)]
    [HttpDelete("{documentId:guid}")]
    public async Task<IActionResult> Delete(
        Guid knowledgeBaseId, Guid documentId, [FromServices] DeleteDocumentHandler handler, CancellationToken ct)
    {
        await handler.HandleAsync(new DeleteDocumentCommand(knowledgeBaseId, documentId), ct);
        return NoContent();
    }

    private void SetETag(DocumentDto dto) => Response.Headers.ETag = RowVersionETag.Format(dto.RowVersion);
}
