using EnterpriseRag.Application.Tests.Fakes;
using EnterpriseRag.Application.Documents;
using EnterpriseRag.Application.Security;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Domain.KnowledgeBases;

namespace EnterpriseRag.Application.Tests.Documents;

public class DocumentAuthorizationTests
{
    private static readonly byte[] PdfBytes = System.Text.Encoding.ASCII.GetBytes("%PDF-1.7 hello world content");

    private readonly TestHarness _h = new();

    public enum Op { List, Get, Upload, Replace, Rename, Delete, Download }

    private static bool IsMutation(Op op) => op is Op.Upload or Op.Replace or Op.Rename or Op.Delete;

    private Task Run(Op op, Guid kbId, Document doc, Guid? documentIdOverride = null, Guid? versionIdOverride = null)
    {
        var documentId = documentIdOverride ?? doc.Id;
        var versionId = versionIdOverride ?? doc.Versions.First().Id;
        var ct = CancellationToken.None;
        return op switch
        {
            Op.List => _h.ListDocuments().HandleAsync(new ListDocumentsQuery(kbId, 1, 20, null), ct),
            Op.Get => _h.GetDocument().HandleAsync(new GetDocumentQuery(kbId, documentId), ct),
            Op.Upload => _h.UploadDocument().HandleAsync(
                new UploadDocumentCommand(kbId, "new.pdf", new MemoryStream(PdfBytes), null), ct),
            Op.Replace => _h.ReplaceDocumentVersion().HandleAsync(
                new ReplaceDocumentVersionCommand(kbId, documentId, "v2.pdf", new MemoryStream(PdfBytes)), ct),
            Op.Rename => _h.RenameDocument().HandleAsync(
                new RenameDocumentCommand(kbId, documentId, "Renamed", Convert.ToBase64String(doc.RowVersion)), ct),
            Op.Delete => _h.DeleteDocument().HandleAsync(new DeleteDocumentCommand(kbId, documentId), ct),
            Op.Download => _h.DownloadDocumentVersion().HandleAsync(new DownloadDocumentVersionQuery(kbId, documentId, versionId), ct),
            _ => throw new ArgumentOutOfRangeException(nameof(op)),
        };
    }

    private (EnterpriseRag.Domain.Identity.User Viewer, EnterpriseRag.Domain.Identity.User Editor,
        EnterpriseRag.Domain.Identity.User Outsider, KnowledgeBase Kb, Document Doc, Document Foreign) Seed()
    {
        var owner = _h.AddUser("owner@example.com", "Owner");
        var editor = _h.AddUser("editor@example.com", "Editor");
        var viewer = _h.AddUser("viewer@example.com", "Viewer");
        var outsider = _h.AddUser("outsider@example.com", "Outsider");
        var kb = _h.AddKnowledgeBase("Docs", owner.Id);
        kb.AddMember(editor.Id, KnowledgeBaseRole.Editor);
        kb.AddMember(viewer.Id, KnowledgeBaseRole.Viewer);
        var other = _h.AddKnowledgeBase("Other", owner.Id);
        other.AddMember(editor.Id, KnowledgeBaseRole.Editor);
        other.AddMember(viewer.Id, KnowledgeBaseRole.Viewer);
        var doc = _h.AddDocument(kb.Id, "Handbook", DocumentVersionStatus.Uploaded);
        doc.RowVersion = [0, 0, 0, 0, 0, 0, 0, 7];
        var foreign = _h.AddDocument(other.Id, "Foreign", DocumentVersionStatus.Uploaded);
        return (viewer, editor, outsider, kb, doc, foreign);
    }

    public static TheoryData<Op> AllOps() => new(Enum.GetValues<Op>());

    [Theory]
    [MemberData(nameof(AllOps))]
    public async Task NonMember_Gets404_ForEveryOperation(Op op)
    {
        var (_, _, outsider, kb, doc, _) = Seed();
        _h.SignInAs(outsider);

        var ex = await Assert.ThrowsAsync<NotFoundException>(() => Run(op, kb.Id, doc));

        Assert.Equal(NotFoundException.KnowledgeBase, ex.Message);
        Assert.Empty(_h.Audit.Entries);
    }

    [Theory]
    [MemberData(nameof(AllOps))]
    public async Task Viewer_ReadsAllowed_MutationsForbidden(Op op)
    {
        var (viewer, _, _, kb, doc, _) = Seed();
        _h.SignInAs(viewer);

        if (IsMutation(op))
        {
            await Assert.ThrowsAsync<AccessDeniedException>(() => Run(op, kb.Id, doc));
            Assert.False(doc.IsDeleted);
            Assert.Equal("Handbook", doc.Title);
        }
        else
        {
            await Run(op, kb.Id, doc);
        }
    }

    [Theory]
    [InlineData(Op.Get)]
    [InlineData(Op.Replace)]
    [InlineData(Op.Rename)]
    [InlineData(Op.Delete)]
    [InlineData(Op.Download)]
    public async Task DocumentIdFromAnotherKb_IsTheSame404AsMissing(Op op)
    {
        var (_, editor, _, kb, doc, foreign) = Seed();
        _h.SignInAs(editor); // editor of both knowledge bases

        var crossKb = await Assert.ThrowsAsync<NotFoundException>(() =>
            Run(op, kb.Id, doc, foreign.Id, foreign.Versions.First().Id));
        var missing = await Assert.ThrowsAsync<NotFoundException>(() =>
            Run(op, kb.Id, doc, Guid.NewGuid(), Guid.NewGuid()));

        Assert.Equal(NotFoundException.Document, missing.Message);
        Assert.Equal(missing.Message, crossKb.Message);
        Assert.False(foreign.IsDeleted);
        Assert.Equal("Foreign", foreign.Title);
    }

    [Fact]
    public async Task NonMember_InvalidInput_Gets404NotValidationError()
    {
        var (_, _, outsider, kb, doc, _) = Seed();
        _h.SignInAs(outsider);
        var longTitle = new string('x', 300);

        await Assert.ThrowsAsync<NotFoundException>(() => _h.UploadDocument().HandleAsync(
            new UploadDocumentCommand(kb.Id, "a.pdf", new MemoryStream(PdfBytes), longTitle), CancellationToken.None));
        await Assert.ThrowsAsync<NotFoundException>(() => _h.UploadDocument().HandleAsync(
            new UploadDocumentCommand(kb.Id, "a.pdf", null!, null), CancellationToken.None));
        await Assert.ThrowsAsync<NotFoundException>(() => _h.RenameDocument().HandleAsync(
            new RenameDocumentCommand(kb.Id, doc.Id, " ", null), CancellationToken.None));
        await Assert.ThrowsAsync<NotFoundException>(() => _h.ReplaceDocumentVersion().HandleAsync(
            new ReplaceDocumentVersionCommand(kb.Id, doc.Id, "a.pdf", null!), CancellationToken.None));
    }

    [Fact]
    public async Task Viewer_InvalidInput_Gets403NotValidationError()
    {
        var (viewer, _, _, kb, doc, _) = Seed();
        _h.SignInAs(viewer);

        await Assert.ThrowsAsync<AccessDeniedException>(() => _h.RenameDocument().HandleAsync(
            new RenameDocumentCommand(kb.Id, doc.Id, " ", null), CancellationToken.None));
        await Assert.ThrowsAsync<AccessDeniedException>(() => _h.UploadDocument().HandleAsync(
            new UploadDocumentCommand(kb.Id, "a.pdf", null!, null), CancellationToken.None));
    }
}
