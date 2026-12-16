using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Security;
using EnterpriseRag.Domain.KnowledgeBases;
using FluentValidation;

namespace EnterpriseRag.Application.Documents;

/// <param name="ExpectedRowVersion">Base64 row version from the client's If-Match; required (stale → 412).</param>
public sealed record RenameDocumentCommand(Guid KnowledgeBaseId, Guid DocumentId, string Title, string? ExpectedRowVersion);

public sealed class RenameDocumentValidator : AbstractValidator<RenameDocumentCommand>
{
    public RenameDocumentValidator()
    {
        DocumentRules.TitleRules(RuleFor(c => c.Title));
        RuleFor(c => c.ExpectedRowVersion)
            .Must(DocumentRules.IsBase64).WithMessage("A base64 row version (If-Match) is required.");
    }
}

/// <summary>Renames a document (Editor and up) with optimistic concurrency.</summary>
public sealed class RenameDocumentHandler(IAppDbContext db, IAsyncQueryExecutor query, IAccessPolicy policy, IAuditLogger audit)
{
    private static readonly RenameDocumentValidator Validator = new();

    public async Task<DocumentDto> HandleAsync(RenameDocumentCommand command, CancellationToken ct)
    {
        await Validator.ValidateAndThrowAsync(command, ct);
        await policy.RequireKnowledgeBaseAsync(command.KnowledgeBaseId, KnowledgeBaseRole.Editor, ct);
        var document = await DocumentRules.RequireDocumentAsync(db, query, command.KnowledgeBaseId, command.DocumentId, ct);

        db.SetExpectedRowVersion(document, Convert.FromBase64String(command.ExpectedRowVersion!));
        document.Rename(command.Title);
        await db.SaveChangesAsync(ct);
        await audit.LogAsync(AuditActions.DocumentRenamed, AuditTargets.Document, document.Id.ToString(), null, ct);
        return DocumentDto.From(document);
    }
}
