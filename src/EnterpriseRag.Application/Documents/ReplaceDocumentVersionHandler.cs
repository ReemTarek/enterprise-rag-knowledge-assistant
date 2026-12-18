using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Security;
using EnterpriseRag.Domain.KnowledgeBases;
using EnterpriseRag.Shared.Options;
using FluentValidation;

namespace EnterpriseRag.Application.Documents;

public sealed record ReplaceDocumentVersionCommand(Guid KnowledgeBaseId, Guid DocumentId, string FileName, Stream Content);

public sealed class ReplaceDocumentVersionValidator : AbstractValidator<ReplaceDocumentVersionCommand>
{
    public ReplaceDocumentVersionValidator() => RuleFor(c => c.Content).NotNull();
}

/// <summary>
/// Uploads a new version of an existing document (Editor and up). The previous versions and their files are kept; the
/// current version only moves once the new one is Uploaded, so a failed replace leaves the document unchanged.
/// A document from another knowledge base, a deleted one and a missing one are the identical 404.
/// </summary>
public sealed class ReplaceDocumentVersionHandler(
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
    private static readonly ReplaceDocumentVersionValidator Validator = new();

    public async Task<DocumentDto> HandleAsync(ReplaceDocumentVersionCommand command, CancellationToken ct)
    {
        currentUser.RequireUserId();
        await policy.RequireKnowledgeBaseAsync(command.KnowledgeBaseId, KnowledgeBaseRole.Editor, ct);
        var document = await DocumentRules.RequireDocumentAsync(db, query, command.KnowledgeBaseId, command.DocumentId, ct);
        await Validator.ValidateAndThrowAsync(command, ct);

        var (name, type) = DocumentUploadPipeline.PrepareFile(command.FileName);
        var pipeline = new DocumentUploadPipeline(db, query, inspector, scanner, storage, options, clock, audit);
        return await pipeline.RunAsync(document, isNewDocument: false, name, type, command.Content, ct);
    }
}
