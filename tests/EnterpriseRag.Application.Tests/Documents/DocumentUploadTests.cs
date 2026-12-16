using System.Security.Cryptography;
using System.Text;
using EnterpriseRag.Application.Documents;
using EnterpriseRag.Application.Security;
using EnterpriseRag.Application.Tests.Fakes;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Domain.Identity;
using EnterpriseRag.Domain.KnowledgeBases;
using FluentValidation;

namespace EnterpriseRag.Application.Tests.Documents;

public class DocumentUploadTests
{
    private static readonly byte[] PdfBytes = Encoding.ASCII.GetBytes("%PDF-1.7 hello world content");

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

    private static UploadDocumentCommand Upload(Guid kbId, string fileName = "report.pdf", byte[]? bytes = null, string? title = null) =>
        new(kbId, fileName, new MemoryStream(bytes ?? PdfBytes), title);

    private static string Sha(byte[] bytes) => Convert.ToHexStringLower(SHA256.HashData(bytes));

    private Document SingleDocument() => _h.Db.AllDocuments.Single();

    [Fact]
    public async Task Upload_ValidPdf_StoresObject_CreatesUploadedVersion_AndSetsCurrent()
    {
        var (_, editor, _, _, kb) = Seed();
        _h.SignInAs(editor);

        var dto = await _h.UploadDocument().HandleAsync(Upload(kb.Id, title: "  Annual report "), CancellationToken.None);

        var doc = SingleDocument();
        var version = Assert.Single(doc.Versions);
        Assert.Equal(DocumentVersionStatus.Uploaded, version.Status);
        Assert.Equal(version.Id, doc.CurrentVersionId);
        Assert.Equal(Sha(PdfBytes), version.Sha256);
        Assert.Equal(PdfBytes.Length, version.SizeBytes);
        Assert.Equal("report.pdf", version.OriginalFileName);
        Assert.Equal("application/pdf", version.ContentType);
        Assert.Equal(kb.Id, version.KnowledgeBaseId);
        Assert.Equal(PdfBytes, _h.Storage.Objects[version.StorageKey]);
        Assert.Equal([version.StorageKey], _h.Scanner.ScannedKeys);
        Assert.Equal(_h.StorageOptions.MaxFileSizeBytes, Assert.Single(_h.Inspector.Calls).MaxBytes);

        Assert.Equal(doc.Id, dto.Id);
        Assert.Equal("Annual report", dto.Title);
        Assert.Equal(kb.Id, dto.KnowledgeBaseId);
        Assert.Equal(DocumentVersionStatus.Uploaded, dto.Status);
        Assert.Equal(version.Id, dto.CurrentVersionId);
        Assert.Equal(1, dto.VersionCount);
        Assert.NotNull(dto.CurrentVersion);
        Assert.Equal(1, dto.CurrentVersion!.VersionNumber);
        Assert.Equal(PdfBytes.Length, dto.CurrentVersion.SizeBytes);

        var entry = Assert.Single(_h.Audit.Entries);
        Assert.Equal(AuditActions.DocumentUploaded, entry.Action);
        Assert.Equal(AuditTargets.Document, entry.TargetType);
        Assert.Equal(doc.Id.ToString(), entry.TargetId);
    }

    [Fact]
    public async Task Upload_WithoutTitle_UsesFileNameWithoutExtension()
    {
        var (owner, _, _, _, kb) = Seed();
        _h.SignInAs(owner);

        var dto = await _h.UploadDocument().HandleAsync(Upload(kb.Id, "Quarterly plan.v2.pdf"), CancellationToken.None);

        Assert.Equal("Quarterly plan.v2", dto.Title);
    }

    [Fact]
    public async Task Upload_TooLongOrControlCharTitle_FailsValidation_WithoutSideEffects()
    {
        var (owner, _, _, _, kb) = Seed();
        _h.SignInAs(owner);

        await Assert.ThrowsAsync<ValidationException>(() =>
            _h.UploadDocument().HandleAsync(Upload(kb.Id, title: new string('x', 256)), CancellationToken.None));
        await Assert.ThrowsAsync<ValidationException>(() =>
            _h.UploadDocument().HandleAsync(Upload(kb.Id, title: "bad\u0007title"), CancellationToken.None));
        Assert.Empty(_h.Db.AllDocuments);
        Assert.Empty(_h.Storage.SavedKeys);
    }

    [Fact]
    public async Task Upload_AsViewer_IsDenied_AsNonMember_NotFound()
    {
        var (_, _, viewer, outsider, kb) = Seed();

        _h.SignInAs(viewer);
        await Assert.ThrowsAsync<AccessDeniedException>(() => _h.UploadDocument().HandleAsync(Upload(kb.Id), CancellationToken.None));

        _h.SignInAs(outsider);
        var ex = await Assert.ThrowsAsync<NotFoundException>(() => _h.UploadDocument().HandleAsync(Upload(kb.Id), CancellationToken.None));
        Assert.Equal(NotFoundException.KnowledgeBase, ex.Message);

        Assert.Empty(_h.Db.AllDocuments);
        Assert.Empty(_h.Storage.SavedKeys);
        Assert.Empty(_h.Inspector.Calls);
    }

    [Theory]
    [InlineData("malware.exe")]
    [InlineData("noextension")]
    [InlineData("archive.zip")]
    [InlineData("")]
    [InlineData("....")]
    public async Task Upload_DisallowedExtension_IsRejectedBeforeAnythingIsStored(string fileName)
    {
        var (owner, _, _, _, kb) = Seed();
        _h.SignInAs(owner);

        var ex = await Assert.ThrowsAsync<FileRejectedException>(() =>
            _h.UploadDocument().HandleAsync(Upload(kb.Id, fileName), CancellationToken.None));

        Assert.Equal(FileRejectionCodes.UnsupportedType, ex.Code);
        Assert.Empty(_h.Db.AllDocuments);
        Assert.Empty(_h.Storage.SavedKeys);
    }

    [Theory]
    [InlineData("a.PDF", DetectedFileType.Pdf)]
    [InlineData("a.docx", DetectedFileType.Docx)]
    [InlineData("a.txt", DetectedFileType.Txt)]
    public async Task Upload_DeclaredTypeFromExtension_MustMatchInspectedType(string fileName, DetectedFileType type)
    {
        var (owner, _, _, _, kb) = Seed();
        _h.SignInAs(owner);
        _h.Inspector.Type = type;

        var dto = await _h.UploadDocument().HandleAsync(Upload(kb.Id, fileName), CancellationToken.None);

        Assert.Equal(DocumentVersion.ContentTypeFor(type), dto.CurrentVersion!.ContentType);
    }

    [Fact]
    public async Task Upload_InspectedTypeDiffersFromExtension_IsContentMismatch_AndCompensated()
    {
        var (owner, _, _, _, kb) = Seed();
        _h.SignInAs(owner);
        _h.Inspector.Type = DetectedFileType.Txt; // e.g. a text file renamed to .pdf

        var ex = await Assert.ThrowsAsync<FileRejectedException>(() =>
            _h.UploadDocument().HandleAsync(Upload(kb.Id, "fake.pdf"), CancellationToken.None));

        Assert.Equal(FileRejectionCodes.ContentMismatch, ex.Code);
        Assert.Empty(_h.Storage.Objects);
        Assert.Equal("content_mismatch", Assert.Single(SingleDocument().Versions).ErrorCode);
    }

    [Fact]
    public async Task Upload_DuplicateHashInKb_Returns409WithExistingId()
    {
        var (owner, editor, _, _, kb) = Seed();
        _h.SignInAs(owner);
        var first = await _h.UploadDocument().HandleAsync(Upload(kb.Id, "first.pdf"), CancellationToken.None);
        _h.Audit.Entries.Clear();

        _h.SignInAs(editor);
        var ex = await Assert.ThrowsAsync<DuplicateDocumentException>(() =>
            _h.UploadDocument().HandleAsync(Upload(kb.Id, "copy.pdf"), CancellationToken.None));

        Assert.IsAssignableFrom<ConflictException>(ex);
        Assert.Equal(first.Id, ex.ExistingDocumentId);
        var copy = _h.Db.AllDocuments.Single(d => d.Id != first.Id);
        var failed = Assert.Single(copy.Versions);
        Assert.Equal(DocumentVersionStatus.Failed, failed.Status);
        Assert.Equal("duplicate", failed.ErrorCode);
        Assert.Null(copy.CurrentVersionId);
        Assert.False(_h.Storage.Objects.ContainsKey(failed.StorageKey));
        Assert.Single(_h.Storage.Objects); // only the original's object remains
        Assert.DoesNotContain(failed.StorageKey, _h.Scanner.ScannedKeys);
        Assert.Equal(AuditActions.DocumentUploadFailed, Assert.Single(_h.Audit.Entries).Action);
    }

    [Fact]
    public async Task Upload_SameHashInOtherKbOrDeletedDocument_IsNotADuplicate()
    {
        var (owner, _, _, _, kb) = Seed();
        var otherKb = _h.AddKnowledgeBase("Other", owner.Id);
        _h.SignInAs(owner);
        await _h.UploadDocument().HandleAsync(Upload(otherKb.Id, "a.pdf"), CancellationToken.None);
        var deleted = await _h.UploadDocument().HandleAsync(Upload(kb.Id, "b.pdf"), CancellationToken.None);
        await _h.DeleteDocument().HandleAsync(new DeleteDocumentCommand(kb.Id, deleted.Id), CancellationToken.None);

        var dto = await _h.UploadDocument().HandleAsync(Upload(kb.Id, "c.pdf"), CancellationToken.None);

        Assert.Equal(DocumentVersionStatus.Uploaded, dto.Status);
    }

    [Fact]
    public async Task Upload_DuplicateHashRace_ConflictOnSave_CompensatesAndThrowsDuplicate()
    {
        var (owner, _, _, _, kb) = Seed();
        _h.SignInAs(owner);

        // A concurrent request commits the same content AFTER our duplicate check (during the scan); our final save then
        // hits the unique index, surfacing as ConflictException (and the EF port clears its change tracker).
        var competitor = Document.Create(kb.Id, "Competitor", owner.Id);
        var competitorVersion = competitor.AddVersion("c.pdf", DetectedFileType.Pdf, "kb/x/y/z", _h.Clock.UtcNow);
        competitor.MarkVersionUploading(competitorVersion.Id);
        competitor.MarkVersionUploaded(competitorVersion.Id, Sha(PdfBytes), PdfBytes.Length);
        _h.Scanner.OnScan = () =>
        {
            _h.Db.AddCommitted(competitor);
            _h.Db.SaveFailures.Enqueue(new ConflictException("The record conflicts with an existing record."));
        };

        var ex = await Assert.ThrowsAsync<DuplicateDocumentException>(() =>
            _h.UploadDocument().HandleAsync(Upload(kb.Id, "mine.pdf"), CancellationToken.None));

        Assert.Equal(competitor.Id, ex.ExistingDocumentId);
        var mine = _h.Db.CommittedDocuments.Single(d => d.Id != competitor.Id);
        var version = Assert.Single(mine.Versions);
        Assert.Equal(DocumentVersionStatus.Failed, version.Status);
        Assert.Equal("duplicate", version.ErrorCode);
        Assert.Null(mine.CurrentVersionId);
        Assert.Empty(_h.Storage.Objects);
        Assert.Equal(AuditActions.DocumentUploadFailed, Assert.Single(_h.Audit.Entries).Action);
    }

    [Fact]
    public async Task Upload_ConflictOnSave_WithoutDuplicate_CompensatesAndRethrowsConflict()
    {
        var (owner, _, _, _, kb) = Seed();
        _h.SignInAs(owner);
        _h.Scanner.OnScan = () => _h.Db.SaveFailures.Enqueue(new ConflictException("stale"));

        var ex = await Assert.ThrowsAsync<ConflictException>(() =>
            _h.UploadDocument().HandleAsync(Upload(kb.Id), CancellationToken.None));

        Assert.IsNotType<DuplicateDocumentException>(ex);
        Assert.Equal("conflict", Assert.Single(_h.Db.CommittedDocuments.Single().Versions).ErrorCode);
        Assert.Empty(_h.Storage.Objects);
    }

    [Theory]
    [InlineData(FileRejectionCodes.Empty)]
    [InlineData(FileRejectionCodes.TooLarge)]
    [InlineData(FileRejectionCodes.UnsupportedType)]
    [InlineData(FileRejectionCodes.ContentMismatch)]
    [InlineData(FileRejectionCodes.Corrupt)]
    public async Task Upload_InspectorRejects_LeavesNoObjectAndMarksFailed(string code)
    {
        var (owner, _, _, _, kb) = Seed();
        _h.SignInAs(owner);
        _h.Inspector.Failure = new FileRejectedException(code);

        var ex = await Assert.ThrowsAsync<FileRejectedException>(() =>
            _h.UploadDocument().HandleAsync(Upload(kb.Id), CancellationToken.None));

        Assert.Equal(code, ex.Code);
        Assert.Empty(_h.Storage.Objects);
        var doc = SingleDocument();
        var version = Assert.Single(doc.Versions);
        Assert.Equal(DocumentVersionStatus.Failed, version.Status);
        Assert.Equal(code, version.ErrorCode);
        Assert.Null(doc.CurrentVersionId);
        Assert.Equal(DocumentVersionStatus.Failed, Assert.Single(_h.Db.CommittedDocuments).Versions.Single().Status);
        Assert.Empty(_h.Scanner.ScannedKeys);
        var entry = Assert.Single(_h.Audit.Entries);
        Assert.Equal(AuditActions.DocumentUploadFailed, entry.Action);
        Assert.Contains(code, entry.DetailsJson);
    }

    [Fact]
    public async Task Upload_StorageFails_CompensatesAndMarksFailed()
    {
        var (owner, _, _, _, kb) = Seed();
        _h.SignInAs(owner);
        var boom = new IOException("disk full");
        _h.Storage.SaveFailure = boom;

        var ex = await Assert.ThrowsAsync<IOException>(() => _h.UploadDocument().HandleAsync(Upload(kb.Id), CancellationToken.None));

        Assert.Same(boom, ex);
        Assert.Empty(_h.Storage.Objects);
        var version = Assert.Single(SingleDocument().Versions);
        Assert.Equal(DocumentVersionStatus.Failed, version.Status);
        Assert.Equal("storage_error", version.ErrorCode);
        Assert.Equal(AuditActions.DocumentUploadFailed, Assert.Single(_h.Audit.Entries).Action);
    }

    [Fact]
    public async Task Upload_CompensationDeleteFails_StillMarksFailed_AndRethrowsOriginal()
    {
        var (owner, _, _, _, kb) = Seed();
        _h.SignInAs(owner);
        _h.Inspector.Failure = new FileRejectedException(FileRejectionCodes.Corrupt);
        _h.Storage.DeleteFailure = new IOException("delete failed");

        var ex = await Assert.ThrowsAsync<FileRejectedException>(() => _h.UploadDocument().HandleAsync(Upload(kb.Id), CancellationToken.None));

        Assert.Equal(FileRejectionCodes.Corrupt, ex.Code);
        Assert.Equal("corrupt", Assert.Single(SingleDocument().Versions).ErrorCode);
    }

    [Fact]
    public async Task Upload_CancellationMidStream_LeavesNoObject()
    {
        var (owner, _, _, _, kb) = Seed();
        _h.SignInAs(owner);
        using var cts = new CancellationTokenSource();
        var content = new CancellingStream(new byte[64], cancelAfterBytes: 8, cts);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            _h.UploadDocument().HandleAsync(new UploadDocumentCommand(kb.Id, "big.pdf", content, null), cts.Token));

        Assert.NotEmpty(_h.Storage.SavedKeys); // a partial object was written...
        Assert.Empty(_h.Storage.Objects); // ...and removed by the compensation
        var version = Assert.Single(SingleDocument().Versions);
        Assert.Equal(DocumentVersionStatus.Failed, version.Status);
        Assert.Equal("cancelled", version.ErrorCode);
        Assert.Equal(DocumentVersionStatus.Failed, _h.Db.CommittedDocuments.Single().Versions.Single().Status);
    }

    [Fact]
    public async Task Upload_ScannerRejects_Compensates()
    {
        var (owner, _, _, _, kb) = Seed();
        _h.SignInAs(owner);
        _h.Scanner.Failure = new FileRejectedException(FileRejectionCodes.Malware);

        var ex = await Assert.ThrowsAsync<FileRejectedException>(() => _h.UploadDocument().HandleAsync(Upload(kb.Id), CancellationToken.None));

        Assert.Equal("malware", ex.Code);
        Assert.Empty(_h.Storage.Objects);
        var doc = SingleDocument();
        Assert.Equal("malware", Assert.Single(doc.Versions).ErrorCode);
        Assert.Null(doc.CurrentVersionId);
    }

    [Fact]
    public async Task StorageKeys_AreGeneratedFromIds_NotUserInput()
    {
        var (owner, _, _, _, kb) = Seed();
        _h.SignInAs(owner);

        await _h.UploadDocument().HandleAsync(Upload(kb.Id, "../../etc/kb/evil name.pdf"), CancellationToken.None);

        var doc = SingleDocument();
        var version = doc.Versions.Single();
        Assert.Equal($"kb/{kb.Id:N}/{doc.Id:N}/{version.Id:N}", version.StorageKey);
        Assert.Equal(StorageKeys.For(kb.Id, doc.Id, version.Id), version.StorageKey);
        Assert.Equal(version.StorageKey, Assert.Single(_h.Inspector.Calls).StorageKey);
        Assert.Equal("evil name.pdf", version.OriginalFileName);
        Assert.DoesNotContain("evil", version.StorageKey, StringComparison.Ordinal);
        Assert.DoesNotContain("..", version.StorageKey, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Audit_NeverContainsFileContentStorageKeysOrFileNames()
    {
        var (owner, _, _, _, kb) = Seed();
        _h.SignInAs(owner);
        const string fileName = "SecretMergerPlan.pdf";
        var content = Encoding.ASCII.GetBytes("%PDF-1.7 TOP-SECRET-CONTENT");

        var dto = await _h.UploadDocument().HandleAsync(Upload(kb.Id, fileName, content), CancellationToken.None);
        await _h.DownloadDocumentVersion().HandleAsync(
            new DownloadDocumentVersionQuery(kb.Id, dto.Id, dto.CurrentVersionId!.Value), CancellationToken.None);
        _h.Inspector.Failure = new FileRejectedException(FileRejectionCodes.Corrupt);
        await Assert.ThrowsAsync<FileRejectedException>(() =>
            _h.UploadDocument().HandleAsync(Upload(kb.Id, "SecretOther.pdf", content), CancellationToken.None));
        _h.Inspector.Failure = null;
        await Assert.ThrowsAsync<DuplicateDocumentException>(() =>
            _h.UploadDocument().HandleAsync(Upload(kb.Id, "SecretCopy.pdf", content), CancellationToken.None));
        await _h.RenameDocument().HandleAsync(
            new RenameDocumentCommand(kb.Id, dto.Id, "Renamed", Convert.ToBase64String(SingleRowVersion(dto.Id))), CancellationToken.None);
        await _h.DeleteDocument().HandleAsync(new DeleteDocumentCommand(kb.Id, dto.Id), CancellationToken.None);
        _h.Clock.Advance(TimeSpan.FromDays(1));
        await _h.PurgeDeletedDocuments().HandleAsync(CancellationToken.None);

        Assert.True(_h.Audit.Entries.Count >= 6);
        var keys = _h.Storage.SavedKeys;
        foreach (var entry in _h.Audit.Entries)
        {
            var json = (entry.DetailsJson ?? string.Empty) + entry.TargetId;
            Assert.DoesNotContain("Secret", json, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("TOP-SECRET", json, StringComparison.Ordinal);
            Assert.DoesNotContain("kb/", json, StringComparison.Ordinal);
            Assert.DoesNotContain(".pdf", json, StringComparison.OrdinalIgnoreCase);
            Assert.All(keys, k => Assert.DoesNotContain(k, json, StringComparison.Ordinal));
            Assert.DoesNotContain(Sha(content), json, StringComparison.Ordinal);
        }
    }

    private byte[] SingleRowVersion(Guid documentId) => _h.Db.AllDocuments.Single(d => d.Id == documentId).RowVersion;

    // ---- Replace (new version) ----

    [Fact]
    public async Task Replace_AddsVersionNumber2_AndMovesCurrentOnlyWhenUploaded()
    {
        var (owner, editor, _, _, kb) = Seed();
        _h.SignInAs(owner);
        var first = await _h.UploadDocument().HandleAsync(Upload(kb.Id, "v1.pdf"), CancellationToken.None);
        Guid? currentDuringUpload = null;
        _h.Scanner.OnScan = () => currentDuringUpload = SingleDocument().CurrentVersionId;

        _h.SignInAs(editor);
        var bytes = Encoding.ASCII.GetBytes("%PDF-1.7 second version");
        var dto = await _h.ReplaceDocumentVersion().HandleAsync(
            new ReplaceDocumentVersionCommand(kb.Id, first.Id, "v2.pdf", new MemoryStream(bytes)), CancellationToken.None);

        Assert.Equal(first.CurrentVersionId, currentDuringUpload); // not moved before the version is Uploaded
        var doc = SingleDocument();
        Assert.Equal(2, doc.Versions.Count);
        var v2 = doc.Versions.Single(v => v.VersionNumber == 2);
        Assert.Equal(v2.Id, doc.CurrentVersionId);
        Assert.Equal(DocumentVersionStatus.Uploaded, v2.Status);
        Assert.Equal("v2.pdf", v2.OriginalFileName);
        Assert.Equal(StorageKeys.For(kb.Id, doc.Id, v2.Id), v2.StorageKey);
        Assert.Equal(2, dto.VersionCount);
        Assert.Equal(2, dto.CurrentVersion!.VersionNumber);
        Assert.Equal(first.Title, dto.Title);
        Assert.Equal(2, _h.Storage.Objects.Count); // v1's file is retained
    }

    [Fact]
    public async Task Replace_FailedUpload_KeepsPreviousCurrentVersion()
    {
        var (owner, _, _, _, kb) = Seed();
        _h.SignInAs(owner);
        var first = await _h.UploadDocument().HandleAsync(Upload(kb.Id, "v1.pdf"), CancellationToken.None);
        _h.Inspector.Failure = new FileRejectedException(FileRejectionCodes.TooLarge);

        await Assert.ThrowsAsync<FileRejectedException>(() => _h.ReplaceDocumentVersion().HandleAsync(
            new ReplaceDocumentVersionCommand(kb.Id, first.Id, "v2.pdf", new MemoryStream(PdfBytes)), CancellationToken.None));

        var doc = SingleDocument();
        Assert.Equal(first.CurrentVersionId, doc.CurrentVersionId);
        var v2 = doc.Versions.Single(v => v.VersionNumber == 2);
        Assert.Equal(DocumentVersionStatus.Failed, v2.Status);
        Assert.Equal("too_large", v2.ErrorCode);
        Assert.Single(_h.Storage.Objects);

        var got = await _h.GetDocument().HandleAsync(new GetDocumentQuery(kb.Id, first.Id), CancellationToken.None);
        Assert.Equal(DocumentVersionStatus.Uploaded, got.Status); // status follows the current version
    }

    [Fact]
    public async Task Replace_OnDeletedOrOtherKbDocument_NotFound()
    {
        var (owner, _, viewer, _, kb) = Seed();
        var otherKb = _h.AddKnowledgeBase("Other", owner.Id);
        var foreign = _h.AddDocument(otherKb.Id, "Foreign", DocumentVersionStatus.Uploaded);
        var deleted = _h.AddDocument(kb.Id, "Deleted", DocumentVersionStatus.Uploaded);
        deleted.Delete(_h.Clock.UtcNow);
        _h.SignInAs(owner);

        foreach (var id in new[] { foreign.Id, deleted.Id, Guid.NewGuid() })
        {
            var ex = await Assert.ThrowsAsync<NotFoundException>(() => _h.ReplaceDocumentVersion().HandleAsync(
                new ReplaceDocumentVersionCommand(kb.Id, id, "v2.pdf", new MemoryStream(PdfBytes)), CancellationToken.None));
            Assert.Equal(NotFoundException.Document, ex.Message);
        }

        _h.SignInAs(viewer);
        await Assert.ThrowsAsync<AccessDeniedException>(() => _h.ReplaceDocumentVersion().HandleAsync(
            new ReplaceDocumentVersionCommand(kb.Id, deleted.Id, "v2.pdf", new MemoryStream(PdfBytes)), CancellationToken.None));
        Assert.Empty(_h.Storage.SavedKeys);
        Assert.Single(foreign.Versions);
    }

    [Fact]
    public async Task Replace_WithIdenticalContentToCurrentVersion_IsDuplicateOfSameDocument()
    {
        var (owner, _, _, _, kb) = Seed();
        _h.SignInAs(owner);
        var first = await _h.UploadDocument().HandleAsync(Upload(kb.Id, "v1.pdf"), CancellationToken.None);

        var ex = await Assert.ThrowsAsync<DuplicateDocumentException>(() => _h.ReplaceDocumentVersion().HandleAsync(
            new ReplaceDocumentVersionCommand(kb.Id, first.Id, "v1-again.pdf", new MemoryStream(PdfBytes)), CancellationToken.None));

        Assert.Equal(first.Id, ex.ExistingDocumentId);
        Assert.Equal(first.CurrentVersionId, SingleDocument().CurrentVersionId);
    }
}
