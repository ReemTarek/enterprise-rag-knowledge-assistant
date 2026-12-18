using EnterpriseRag.Application.Documents;
using EnterpriseRag.Application.Security;
using EnterpriseRag.Application.Tests.Fakes;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Domain.Identity;
using EnterpriseRag.Domain.KnowledgeBases;
using FluentValidation;

namespace EnterpriseRag.Application.Tests.Documents;

public class DocumentQueryAndMutationTests
{
    private readonly TestHarness _h = new();

    private (User Owner, User Editor, User Viewer, User Outsider, KnowledgeBase Kb) Seed()
    {
        var owner = _h.AddUser("owner@example.com", "Owner");
        var editor = _h.AddUser("editor@example.com", "Editor");
        var viewer = _h.AddUser("viewer@example.com", "Viewer");
        var outsider = _h.AddUser("outsider@example.com", "Outsider");
        var kb = _h.AddKnowledgeBase("Docs", owner.Id);
        kb.AddMember(editor.Id, KnowledgeBaseRole.Editor);
        kb.AddMember(viewer.Id, KnowledgeBaseRole.Viewer);
        return (owner, editor, viewer, outsider, kb);
    }

    // ---- Download ----

    [Fact]
    public async Task Download_ByViewer_ReturnsStream_AndAudits()
    {
        var (_, _, viewer, outsider, kb) = Seed();
        var doc = _h.AddDocument(kb.Id, "Handbook", DocumentVersionStatus.Uploaded);
        var version = doc.Versions.Single();
        _h.SignInAs(viewer);

        var result = await _h.DownloadDocumentVersion().HandleAsync(
            new DownloadDocumentVersionQuery(kb.Id, doc.Id, version.Id), CancellationToken.None);

        using var copy = new MemoryStream();
        await result.Content.CopyToAsync(copy);
        Assert.Equal(_h.Storage.Objects[version.StorageKey], copy.ToArray());
        Assert.Equal("Handbook.pdf", result.FileName);
        Assert.Equal("application/pdf", result.ContentType);
        Assert.Equal(version.SizeBytes, result.Size);
        var entry = Assert.Single(_h.Audit.Entries);
        Assert.Equal(AuditActions.DocumentDownloaded, entry.Action);
        Assert.Equal(doc.Id.ToString(), entry.TargetId);

        _h.SignInAs(outsider);
        var ex = await Assert.ThrowsAsync<NotFoundException>(() => _h.DownloadDocumentVersion().HandleAsync(
            new DownloadDocumentVersionQuery(kb.Id, doc.Id, version.Id), CancellationToken.None));
        Assert.Equal(NotFoundException.KnowledgeBase, ex.Message);
    }

    [Theory]
    [InlineData(DocumentVersionStatus.Pending)]
    [InlineData(DocumentVersionStatus.Uploading)]
    [InlineData(DocumentVersionStatus.Failed)]
    public async Task Download_NonDownloadableStatus_NotFound(DocumentVersionStatus status)
    {
        var (_, _, viewer, _, kb) = Seed();
        var doc = _h.AddDocument(kb.Id, "Handbook", DocumentVersionStatus.Uploaded, status);
        var version = doc.Versions.Single(v => v.VersionNumber == 2);
        _h.SignInAs(viewer);

        var ex = await Assert.ThrowsAsync<NotFoundException>(() => _h.DownloadDocumentVersion().HandleAsync(
            new DownloadDocumentVersionQuery(kb.Id, doc.Id, version.Id), CancellationToken.None));

        Assert.Equal(NotFoundException.Document, ex.Message);
        Assert.Empty(_h.Audit.Entries);
    }

    [Fact]
    public async Task Download_ObjectMissingInStorage_NotFound_AuditsWarningWithoutStorageKey()
    {
        var (_, _, viewer, _, kb) = Seed();
        var doc = _h.AddDocument(kb.Id, "Handbook", DocumentVersionStatus.Uploaded);
        var version = doc.Versions.Single();
        var key = version.StorageKey;
        _h.Storage.Objects.Remove(key);
        _h.SignInAs(viewer);

        var ex = await Assert.ThrowsAsync<NotFoundException>(() => _h.DownloadDocumentVersion().HandleAsync(
            new DownloadDocumentVersionQuery(kb.Id, doc.Id, version.Id), CancellationToken.None));

        Assert.Equal(NotFoundException.Document, ex.Message);
        var entry = Assert.Single(_h.Audit.Entries);
        Assert.Equal(AuditActions.DocumentObjectMissing, entry.Action);
        Assert.Equal(doc.Id.ToString(), entry.TargetId);
        Assert.Contains(version.Id.ToString(), entry.DetailsJson);
        Assert.DoesNotContain(key, entry.DetailsJson ?? string.Empty);
        Assert.DoesNotContain(key, ex.Message);
    }

    [Fact]
    public async Task Download_VersionOfOtherDocument_NotFound()
    {
        var (owner, _, viewer, _, kb) = Seed();
        var otherKb = _h.AddKnowledgeBase("Other", owner.Id);
        otherKb.AddMember(viewer.Id, KnowledgeBaseRole.Viewer);
        var doc = _h.AddDocument(kb.Id, "Mine", DocumentVersionStatus.Uploaded);
        var sibling = _h.AddDocument(kb.Id, "Sibling", DocumentVersionStatus.Uploaded);
        var foreign = _h.AddDocument(otherKb.Id, "Foreign", DocumentVersionStatus.Uploaded);
        var deleted = _h.AddDocument(kb.Id, "Deleted", DocumentVersionStatus.Uploaded);
        deleted.Delete(_h.Clock.UtcNow);
        _h.SignInAs(viewer);

        var attempts = new (Guid DocumentId, Guid VersionId)[]
        {
            (doc.Id, sibling.Versions.Single().Id), // version of another document via this document's route
            (foreign.Id, foreign.Versions.Single().Id), // document of KB B via KB A's route (viewer is a member of both)
            (deleted.Id, deleted.Versions.Single().Id),
            (doc.Id, Guid.NewGuid()),
        };
        foreach (var (documentId, versionId) in attempts)
        {
            var ex = await Assert.ThrowsAsync<NotFoundException>(() => _h.DownloadDocumentVersion().HandleAsync(
                new DownloadDocumentVersionQuery(kb.Id, documentId, versionId), CancellationToken.None));
            Assert.Equal(NotFoundException.Document, ex.Message);
        }

        Assert.Empty(_h.Audit.Entries);
    }

    // ---- Get ----

    [Fact]
    public async Task Get_DocumentFromOtherKb_NotFoundIdenticalToMissing()
    {
        var (owner, _, viewer, _, kb) = Seed();
        var otherKb = _h.AddKnowledgeBase("Other", owner.Id);
        otherKb.AddMember(viewer.Id, KnowledgeBaseRole.Viewer);
        var foreign = _h.AddDocument(otherKb.Id, "Foreign", DocumentVersionStatus.Uploaded);
        var deleted = _h.AddDocument(kb.Id, "Deleted", DocumentVersionStatus.Uploaded);
        deleted.Delete(_h.Clock.UtcNow);
        _h.SignInAs(viewer);

        var missing = await Assert.ThrowsAsync<NotFoundException>(() =>
            _h.GetDocument().HandleAsync(new GetDocumentQuery(kb.Id, Guid.NewGuid()), CancellationToken.None));
        var crossKb = await Assert.ThrowsAsync<NotFoundException>(() =>
            _h.GetDocument().HandleAsync(new GetDocumentQuery(kb.Id, foreign.Id), CancellationToken.None));
        var gone = await Assert.ThrowsAsync<NotFoundException>(() =>
            _h.GetDocument().HandleAsync(new GetDocumentQuery(kb.Id, deleted.Id), CancellationToken.None));

        Assert.Equal(NotFoundException.Document, missing.Message);
        Assert.Equal(missing.Message, crossKb.Message);
        Assert.Equal(missing.Message, gone.Message);
    }

    [Fact]
    public async Task Get_IncludesVersionsNewestFirst()
    {
        var (_, _, viewer, _, kb) = Seed();
        var doc = _h.AddDocument(kb.Id, "Handbook", DocumentVersionStatus.Uploaded, DocumentVersionStatus.Failed, DocumentVersionStatus.Uploaded);
        doc.RowVersion = [1, 2, 3];
        _h.SignInAs(viewer);

        var dto = await _h.GetDocument().HandleAsync(new GetDocumentQuery(kb.Id, doc.Id), CancellationToken.None);

        Assert.Equal([3, 2, 1], dto.Versions!.Select(v => v.VersionNumber));
        Assert.Equal(3, dto.VersionCount);
        Assert.Equal(3, dto.CurrentVersion!.VersionNumber);
        Assert.Equal("storage_error", dto.Versions![1].ErrorCode);
        Assert.Equal(Convert.ToBase64String([1, 2, 3]), dto.RowVersion);
    }

    [Fact]
    public async Task Get_AllVersionsFailed_StatusIsLatestVersionStatus()
    {
        var (_, _, viewer, _, kb) = Seed();
        var doc = _h.AddDocument(kb.Id, "Broken", DocumentVersionStatus.Failed);
        _h.SignInAs(viewer);

        var dto = await _h.GetDocument().HandleAsync(new GetDocumentQuery(kb.Id, doc.Id), CancellationToken.None);

        Assert.Equal(DocumentVersionStatus.Failed, dto.Status);
        Assert.Null(dto.CurrentVersionId);
        Assert.Null(dto.CurrentVersion);
    }

    // ---- List ----

    [Fact]
    public async Task List_Paged_FiltersByStatus_ExcludesDeleted()
    {
        var (owner, _, viewer, outsider, kb) = Seed();
        var otherKb = _h.AddKnowledgeBase("Other", owner.Id);
        var a = _h.AddDocument(kb.Id, "A", DocumentVersionStatus.Uploaded);
        var b = _h.AddDocument(kb.Id, "B", DocumentVersionStatus.Failed);
        var c = _h.AddDocument(kb.Id, "C", DocumentVersionStatus.Uploaded, DocumentVersionStatus.Failed); // current = v1 Uploaded
        var d = _h.AddDocument(kb.Id, "D", DocumentVersionStatus.Uploaded);
        d.Delete(_h.Clock.UtcNow);
        _h.AddDocument(otherKb.Id, "Foreign", DocumentVersionStatus.Uploaded);
        a.UpdatedAt = _h.Clock.UtcNow.AddMinutes(1);
        b.UpdatedAt = _h.Clock.UtcNow.AddMinutes(3);
        c.UpdatedAt = _h.Clock.UtcNow.AddMinutes(2);
        _h.SignInAs(viewer);

        var all = await _h.ListDocuments().HandleAsync(new ListDocumentsQuery(kb.Id, 1, 20, null, IncludeFailed: true), CancellationToken.None);
        Assert.Equal(3, all.TotalCount);
        Assert.Equal(["B", "C", "A"], all.Items.Select(i => i.Title)); // newest UpdatedAt first

        var page2 = await _h.ListDocuments().HandleAsync(new ListDocumentsQuery(kb.Id, 2, 2, null, IncludeFailed: true), CancellationToken.None);
        Assert.Equal(["A"], page2.Items.Select(i => i.Title));
        Assert.Equal(3, page2.TotalCount);
        Assert.Equal(2, page2.Page);

        var uploaded = await _h.ListDocuments().HandleAsync(
            new ListDocumentsQuery(kb.Id, 1, 20, DocumentVersionStatus.Uploaded), CancellationToken.None);
        Assert.Equal(["C", "A"], uploaded.Items.Select(i => i.Title));
        Assert.Equal(2, uploaded.TotalCount);

        var failed = await _h.ListDocuments().HandleAsync(
            new ListDocumentsQuery(kb.Id, 1, 20, DocumentVersionStatus.Failed, IncludeFailed: true), CancellationToken.None);
        Assert.Equal(["B"], failed.Items.Select(i => i.Title));
        Assert.Null(failed.Items[0].Versions); // list items carry only the current version

        _h.SignInAs(outsider);
        await Assert.ThrowsAsync<NotFoundException>(() =>
            _h.ListDocuments().HandleAsync(new ListDocumentsQuery(kb.Id, 1, 20, null), CancellationToken.None));
    }

    [Fact]
    public async Task List_ExcludesFailedFirstUploads_UnlessIncluded_AndCountsThem()
    {
        var (_, _, viewer, _, kb) = Seed();
        _h.AddDocument(kb.Id, "Good", DocumentVersionStatus.Uploaded);
        _h.AddDocument(kb.Id, "Broken", DocumentVersionStatus.Failed); // only version failed
        _h.AddDocument(kb.Id, "Broken2", DocumentVersionStatus.Failed);
        _h.AddDocument(kb.Id, "Mixed", DocumentVersionStatus.Uploaded, DocumentVersionStatus.Failed); // current stays v1
        _h.SignInAs(viewer);

        var def = await _h.ListDocuments().HandleAsync(new ListDocumentsQuery(kb.Id, 1, 20, null), CancellationToken.None);
        Assert.Equal(2, def.TotalCount);
        Assert.Equal(["Good", "Mixed"], def.Items.Select(i => i.Title).Order());
        Assert.Equal(2, def.FailedCount);

        var all = await _h.ListDocuments().HandleAsync(new ListDocumentsQuery(kb.Id, 1, 20, null, IncludeFailed: true), CancellationToken.None);
        Assert.Equal(4, all.TotalCount);
        Assert.Equal(2, all.FailedCount);

        var failedOnly = await _h.ListDocuments().HandleAsync(
            new ListDocumentsQuery(kb.Id, 1, 20, DocumentVersionStatus.Failed), CancellationToken.None);
        Assert.Equal(0, failedOnly.TotalCount); // failed first uploads stay hidden unless requested
    }

    [Fact]
    public async Task List_HugePage_DoesNotOverflow()
    {
        var (_, _, viewer, _, kb) = Seed();
        _h.AddDocument(kb.Id, "A", DocumentVersionStatus.Uploaded);
        _h.SignInAs(viewer);

        var result = await _h.ListDocuments().HandleAsync(
            new ListDocumentsQuery(kb.Id, int.MaxValue, int.MaxValue, null), CancellationToken.None);

        Assert.Empty(result.Items);
        Assert.Equal(1, result.TotalCount);
        Assert.Equal(Paging.MaxPageSize, result.PageSize);
    }

    // ---- Delete ----

    [Fact]
    public async Task Delete_SoftDeletes_AndAudits_EditorAllowed_ViewerDenied()
    {
        var (_, editor, viewer, outsider, kb) = Seed();
        var doc = _h.AddDocument(kb.Id, "Handbook", DocumentVersionStatus.Uploaded);

        _h.SignInAs(viewer);
        await Assert.ThrowsAsync<AccessDeniedException>(() =>
            _h.DeleteDocument().HandleAsync(new DeleteDocumentCommand(kb.Id, doc.Id), CancellationToken.None));
        _h.SignInAs(outsider);
        await Assert.ThrowsAsync<NotFoundException>(() =>
            _h.DeleteDocument().HandleAsync(new DeleteDocumentCommand(kb.Id, doc.Id), CancellationToken.None));
        Assert.False(doc.IsDeleted);

        _h.SignInAs(editor);
        await _h.DeleteDocument().HandleAsync(new DeleteDocumentCommand(kb.Id, doc.Id), CancellationToken.None);

        Assert.True(doc.IsDeleted);
        Assert.Equal(_h.Clock.UtcNow, doc.DeletedAt);
        Assert.Equal(DocumentVersionStatus.Deleting, doc.Versions.Single().Status);
        Assert.NotEmpty(_h.Storage.Objects); // the file stays until the purge
        var entry = Assert.Single(_h.Audit.Entries);
        Assert.Equal(AuditActions.DocumentDeleted, entry.Action);
        Assert.Equal(doc.Id.ToString(), entry.TargetId);

        var again = await Assert.ThrowsAsync<NotFoundException>(() =>
            _h.DeleteDocument().HandleAsync(new DeleteDocumentCommand(kb.Id, doc.Id), CancellationToken.None));
        Assert.Equal(NotFoundException.Document, again.Message);
        await Assert.ThrowsAsync<NotFoundException>(() =>
            _h.GetDocument().HandleAsync(new GetDocumentQuery(kb.Id, doc.Id), CancellationToken.None));
    }

    // ---- Rename ----

    [Fact]
    public async Task Rename_RequiresRowVersion_ConflictOnStale()
    {
        var (_, editor, viewer, _, kb) = Seed();
        var doc = _h.AddDocument(kb.Id, "Old", DocumentVersionStatus.Uploaded);
        doc.RowVersion = [0, 0, 0, 0, 0, 0, 0, 9];
        var current = Convert.ToBase64String(doc.RowVersion);
        _h.SignInAs(editor);

        await Assert.ThrowsAsync<ValidationException>(() =>
            _h.RenameDocument().HandleAsync(new RenameDocumentCommand(kb.Id, doc.Id, "New", null), CancellationToken.None));
        await Assert.ThrowsAsync<ValidationException>(() =>
            _h.RenameDocument().HandleAsync(new RenameDocumentCommand(kb.Id, doc.Id, "New", "not base64!"), CancellationToken.None));
        await Assert.ThrowsAsync<ValidationException>(() =>
            _h.RenameDocument().HandleAsync(new RenameDocumentCommand(kb.Id, doc.Id, " ", current), CancellationToken.None));
        await Assert.ThrowsAsync<ValidationException>(() =>
            _h.RenameDocument().HandleAsync(new RenameDocumentCommand(kb.Id, doc.Id, new string('x', 256), current), CancellationToken.None));
        await Assert.ThrowsAsync<ConcurrencyConflictException>(() => _h.RenameDocument().HandleAsync(
            new RenameDocumentCommand(kb.Id, doc.Id, "New", Convert.ToBase64String(new byte[] { 0, 0, 0, 0, 0, 0, 0, 1 })), CancellationToken.None));
        Assert.Equal("Old", doc.Title);

        _h.SignInAs(viewer);
        await Assert.ThrowsAsync<AccessDeniedException>(() =>
            _h.RenameDocument().HandleAsync(new RenameDocumentCommand(kb.Id, doc.Id, "New", current), CancellationToken.None));

        _h.SignInAs(editor);
        var dto = await _h.RenameDocument().HandleAsync(new RenameDocumentCommand(kb.Id, doc.Id, "  New  ", current), CancellationToken.None);
        Assert.Equal("New", dto.Title);
        Assert.Equal("New", doc.Title);
        Assert.Equal(AuditActions.DocumentRenamed, Assert.Single(_h.Audit.Entries).Action);
    }
}
