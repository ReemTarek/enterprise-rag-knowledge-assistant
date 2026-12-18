using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Security;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Domain.KnowledgeBases;
using EnterpriseRag.Shared.Options;
using FluentValidation;

namespace EnterpriseRag.Application.Documents;

/// <param name="FileName">Client-supplied file name: sanitised for display only; its extension declares the type.</param>
/// <param name="Content">The request body stream; read exactly once, never buffered.</param>
/// <param name="Title">Optional title; defaults to the file name without extension.</param>
public sealed record UploadDocumentCommand(Guid KnowledgeBaseId, string FileName, Stream Content, string? Title);

public sealed class UploadDocumentValidator : AbstractValidator<UploadDocumentCommand>
{
    public UploadDocumentValidator()
    {
        RuleFor(c => c.Content).NotNull();
        When(c => c.Title is not null, () => DocumentRules.TitleRules(RuleFor(c => c.Title!)));
    }
}

/// <summary>
/// Creates a document from an uploaded file (Editor and up). See <see cref="DocumentUploadPipeline"/> for the lifecycle,
/// duplicate handling and compensation. Errors: non-member 404, Viewer 403, <c>FileRejectedException</c> (400/413),
/// <c>DuplicateDocumentException</c> (409).
/// </summary>
public sealed class UploadDocumentHandler(
    IAppDbContext db,
    IAsyncQueryExecutor query,
    IAccessPolicy policy,
    ICurrentUserService currentUser,
    IFileInspector inspector,
    IFileScanner scanner,
    IFileStorageService storage,
    StorageOptions options,
    IDateTimeProvider clock,
    IAuditLogger audit)
{
    private static readonly UploadDocumentValidator Validator = new();

    public async Task<DocumentDto> HandleAsync(UploadDocumentCommand command, CancellationToken ct)
    {
        var userId = currentUser.RequireUserId();
        await policy.RequireKnowledgeBaseAsync(command.KnowledgeBaseId, KnowledgeBaseRole.Editor, ct);
        await Validator.ValidateAndThrowAsync(command, ct);

        var (name, type) = DocumentUploadPipeline.PrepareFile(command.FileName);
        var title = command.Title ?? FileNameSanitizer.WithoutExtension(name.Name);
        var document = Document.Create(command.KnowledgeBaseId, title, userId);

        var pipeline = new DocumentUploadPipeline(db, query, inspector, scanner, storage, options, clock, audit);
        return await pipeline.RunAsync(document, isNewDocument: true, name, type, command.Content, ct);
    }
}
