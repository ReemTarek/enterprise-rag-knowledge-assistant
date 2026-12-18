using EnterpriseRag.Domain.Common;
using EnterpriseRag.Domain.Documents;
using Xunit;

namespace EnterpriseRag.Domain.Tests.Documents;

public class DocumentTests
{
    private static readonly DateTime Now = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly string Hash = new('a', 64);

    private static Document NewDoc() => Document.Create(Guid.NewGuid(), "Title", Guid.NewGuid());

    private static DocumentVersion AddUploaded(Document doc, string hash = "")
    {
        var v = doc.AddVersion("a.pdf", DetectedFileType.Pdf, "key/" + Guid.NewGuid(), Now);
        doc.MarkVersionUploading(v.Id);
        doc.MarkVersionUploaded(v.Id, hash.Length == 0 ? Hash : hash, 10);
        return v;
    }

    [Fact]
    public void Create_TrimsTitle_AndRejectsEmptyOrTooLong()
    {
        var by = Guid.NewGuid();
        var doc = Document.Create(Guid.NewGuid(), "  Hello  ", by);
        Assert.Equal("Hello", doc.Title);
        Assert.Equal(by.ToString(), doc.CreatedBy);
        Assert.Equal(1, doc.NextVersionNumber);
        Assert.Null(doc.CurrentVersionId);
        Assert.Empty(doc.Versions);
        Assert.Throws<DomainException>(() => Document.Create(Guid.NewGuid(), "   ", by));
        Assert.Throws<DomainException>(() => Document.Create(Guid.NewGuid(), new string('x', 256), by));
        Assert.Equal(255, Document.Create(Guid.NewGuid(), new string('x', 255), by).Title.Length);
    }

    [Fact]
    public void Rename_TrimsAndValidates()
    {
        var doc = NewDoc();
        doc.Rename("  New  ");
        Assert.Equal("New", doc.Title);
        Assert.Throws<DomainException>(() => doc.Rename(""));
        Assert.Throws<DomainException>(() => doc.Rename(new string('x', 256)));
        Assert.Equal("New", doc.Title);
    }

    [Fact]
    public void AddVersion_NumbersSequentially_StartsPending()
    {
        var doc = NewDoc();
        var v1 = doc.AddVersion("a.pdf", DetectedFileType.Pdf, "k1", Now);
        var v2 = doc.AddVersion("b.pdf", DetectedFileType.Pdf, "k2", Now);
        Assert.Equal(1, v1.VersionNumber);
        Assert.Equal(2, v2.VersionNumber);
        Assert.Equal(3, doc.NextVersionNumber);
        Assert.Equal(DocumentVersionStatus.Pending, v1.Status);
        Assert.Equal(doc.Id, v1.DocumentId);
        Assert.Equal(2, doc.Versions.Count);
        Assert.Null(doc.CurrentVersionId);
    }

    [Fact]
    public void AddVersion_CopiesKnowledgeBaseId_ToVersion()
    {
        var kbId = Guid.NewGuid();
        var doc = Document.Create(kbId, "Title", Guid.NewGuid());
        var v = doc.AddVersion("a.pdf", DetectedFileType.Pdf, "k1", Now);
        Assert.Equal(kbId, v.KnowledgeBaseId);
    }

    [Fact]
    public void AddVersion_RejectsNonUtcClock()
    {
        var doc = NewDoc();
        Assert.Throws<DomainException>(() => doc.AddVersion("a.pdf", DetectedFileType.Pdf, "k", DateTime.Now));
        Assert.Throws<DomainException>(() =>
            doc.AddVersion("a.pdf", DetectedFileType.Pdf, "k", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Unspecified)));
    }

    [Theory]
    [InlineData("", "k")]
    [InlineData("   ", "k")]
    [InlineData("a\nb.pdf", "k")]
    [InlineData("a.pdf", "")]
    public void AddVersion_RejectsBadFileNameOrStorageKey(string name, string key)
    {
        var doc = NewDoc();
        Assert.Throws<DomainException>(() => doc.AddVersion(name, DetectedFileType.Pdf, key, Now));
        Assert.Throws<DomainException>(() => doc.AddVersion(new string('a', 256), DetectedFileType.Pdf, "k", Now));
        Assert.Throws<DomainException>(() => doc.AddVersion("a.pdf", DetectedFileType.Pdf, new string('k', 513), Now));
        Assert.Empty(doc.Versions);
        Assert.Equal(1, doc.NextVersionNumber);
    }

    [Fact]
    public void AddVersion_FailedVersionsDoNotCountTowardCap()
    {
        var doc = NewDoc();
        for (var i = 0; i < 50; i++)
        {
            var v = doc.AddVersion("a.pdf", DetectedFileType.Pdf, "k" + i, Now);
            doc.MarkVersionUploading(v.Id);
            doc.MarkVersionFailed(v.Id, "corrupt");
        }

        var extra = doc.AddVersion("a.pdf", DetectedFileType.Pdf, "extra", Now);
        Assert.Equal(51, extra.VersionNumber);
    }

    [Fact]
    public void AddVersion_CapStillAppliesToNonFailedVersions()
    {
        var doc = NewDoc();
        for (var i = 0; i < 49; i++)
        {
            doc.AddVersion("a.pdf", DetectedFileType.Pdf, "k" + i, Now);
        }

        var failed = doc.AddVersion("a.pdf", DetectedFileType.Pdf, "kf", Now);
        doc.MarkVersionUploading(failed.Id);
        doc.MarkVersionFailed(failed.Id, "corrupt");

        doc.AddVersion("a.pdf", DetectedFileType.Pdf, "k50", Now); // 50 non-failed versions now
        Assert.Throws<DomainException>(() => doc.AddVersion("a.pdf", DetectedFileType.Pdf, "k51", Now));
    }

    [Fact]
    public void AddVersion_Over50_Throws()
    {
        var doc = NewDoc();
        for (var i = 0; i < 50; i++)
        {
            doc.AddVersion("a.pdf", DetectedFileType.Pdf, "k" + i, Now);
        }

        Assert.Throws<DomainException>(() => doc.AddVersion("a.pdf", DetectedFileType.Pdf, "k50", Now));
    }

    [Theory]
    [InlineData(DetectedFileType.Pdf, "application/pdf")]
    [InlineData(DetectedFileType.Docx, "application/vnd.openxmlformats-officedocument.wordprocessingml.document")]
    [InlineData(DetectedFileType.Txt, "text/plain; charset=utf-8")]
    public void ContentType_IsDerivedFromDetectedType(DetectedFileType type, string expected)
    {
        var v = NewDoc().AddVersion("f", type, "k", Now);
        Assert.Equal(expected, v.ContentType);
        Assert.Equal(type, v.FileType);
    }

    [Fact]
    public void Transitions_FollowTable_AndRejectIllegalOnes()
    {
        var all = Enum.GetValues<DocumentVersionStatus>();
        var legal = new HashSet<(DocumentVersionStatus, DocumentVersionStatus)>
        {
            (DocumentVersionStatus.Pending, DocumentVersionStatus.Uploading),
            (DocumentVersionStatus.Uploading, DocumentVersionStatus.Uploaded),
            (DocumentVersionStatus.Uploading, DocumentVersionStatus.Failed),
            (DocumentVersionStatus.Uploaded, DocumentVersionStatus.Processing),
            (DocumentVersionStatus.Processing, DocumentVersionStatus.Indexed),
            (DocumentVersionStatus.Processing, DocumentVersionStatus.Failed),
            (DocumentVersionStatus.Failed, DocumentVersionStatus.Processing),
            (DocumentVersionStatus.Indexed, DocumentVersionStatus.Deleting),
            (DocumentVersionStatus.Uploaded, DocumentVersionStatus.Deleting),
            (DocumentVersionStatus.Failed, DocumentVersionStatus.Deleting),
            (DocumentVersionStatus.Processing, DocumentVersionStatus.Deleting),
            (DocumentVersionStatus.Deleting, DocumentVersionStatus.Deleted),
        };

        foreach (var from in all)
        {
            foreach (var to in all)
            {
                Assert.Equal(legal.Contains((from, to)), DocumentVersion.CanTransitionTo(from, to));
            }
        }

        Assert.Equal(64, all.Length * all.Length);
    }

    [Fact]
    public void IllegalTransitions_ThroughDocumentApi_Throw()
    {
        var doc = NewDoc();
        var v = doc.AddVersion("a.pdf", DetectedFileType.Pdf, "k", Now);
        Assert.Throws<DomainException>(() => doc.MarkVersionUploaded(v.Id, Hash, 1)); // Pending -> Uploaded
        Assert.Throws<DomainException>(() => doc.MarkVersionFailed(v.Id, "boom")); // Pending -> Failed
        doc.MarkVersionUploading(v.Id);
        Assert.Throws<DomainException>(() => doc.MarkVersionUploading(v.Id));
        Assert.Equal(DocumentVersionStatus.Uploading, v.Status);
        Assert.Null(doc.CurrentVersionId);
    }

    [Fact]
    public void MarkVersionUploaded_SetsCurrentVersion_ToHighestUploaded()
    {
        var doc = NewDoc();
        var v1 = AddUploaded(doc);
        Assert.Equal(v1.Id, doc.CurrentVersionId);
        var v2 = AddUploaded(doc);
        Assert.Equal(v2.Id, doc.CurrentVersionId);
        Assert.Equal(DocumentVersionStatus.Uploaded, v2.Status);
        Assert.Equal(Hash, v2.Sha256);
        Assert.Equal(10, v2.SizeBytes);
    }

    [Fact]
    public void MarkVersionUploaded_OlderVersionAfterNewer_DoesNotMovePointerBackwards()
    {
        var doc = NewDoc();
        var v1 = doc.AddVersion("a.pdf", DetectedFileType.Pdf, "k1", Now);
        var v2 = doc.AddVersion("b.pdf", DetectedFileType.Pdf, "k2", Now);
        doc.MarkVersionUploading(v1.Id);
        doc.MarkVersionUploading(v2.Id);
        doc.MarkVersionUploaded(v2.Id, Hash, 5);
        doc.MarkVersionUploaded(v1.Id, Hash, 5);
        Assert.Equal(v2.Id, doc.CurrentVersionId);
    }

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("zzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzzz")]
    [InlineData("aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa")]
    public void MarkVersionUploaded_RejectsBadHashOrZeroSize(string hash)
    {
        var doc = NewDoc();
        var v = doc.AddVersion("a.pdf", DetectedFileType.Pdf, "k", Now);
        doc.MarkVersionUploading(v.Id);
        Assert.Throws<DomainException>(() => doc.MarkVersionUploaded(v.Id, hash, 1));
        Assert.Throws<DomainException>(() => doc.MarkVersionUploaded(v.Id, Hash, 0));
        Assert.Throws<DomainException>(() => doc.MarkVersionUploaded(v.Id, Hash, -5));
        Assert.Equal(DocumentVersionStatus.Uploading, v.Status);
        Assert.Null(doc.CurrentVersionId);
    }

    [Fact]
    public void MarkVersionUploaded_NormalisesHashToLowercase()
    {
        var doc = NewDoc();
        var v = AddUploaded(doc, new string('A', 64));
        Assert.Equal(new string('a', 64), v.Sha256);
    }

    [Fact]
    public void MarkVersionFailed_KeepsPreviousCurrentVersion()
    {
        var doc = NewDoc();
        var v1 = AddUploaded(doc);
        var v2 = doc.AddVersion("b.pdf", DetectedFileType.Pdf, "k2", Now);
        doc.MarkVersionUploading(v2.Id);
        doc.MarkVersionFailed(v2.Id, "storage_error");
        Assert.Equal(v1.Id, doc.CurrentVersionId);
        Assert.Equal(DocumentVersionStatus.Failed, v2.Status);
        Assert.Equal("storage_error", v2.ErrorCode);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Bad Code")]
    [InlineData("UPPER")]
    public void MarkVersionFailed_RejectsBadErrorCode(string code)
    {
        var doc = NewDoc();
        var v = doc.AddVersion("a.pdf", DetectedFileType.Pdf, "k", Now);
        doc.MarkVersionUploading(v.Id);
        Assert.Throws<DomainException>(() => doc.MarkVersionFailed(v.Id, code));
        Assert.Throws<DomainException>(() => doc.MarkVersionFailed(v.Id, new string('a', 65)));
    }

    [Fact]
    public void UnknownVersionId_ThrowsDomainException()
    {
        var doc = NewDoc();
        Assert.Throws<DomainException>(() => doc.MarkVersionUploading(Guid.NewGuid()));
        Assert.Throws<DomainException>(() => doc.MarkVersionUploaded(Guid.NewGuid(), Hash, 1));
        Assert.Throws<DomainException>(() => doc.MarkVersionFailed(Guid.NewGuid(), "x"));
    }

    [Fact]
    public void Delete_MovesProcessingVersionToDeleting()
    {
        var doc = NewDoc();
        var v = AddUploaded(doc);
        typeof(DocumentVersion).GetProperty(nameof(DocumentVersion.Status))!.SetValue(v, DocumentVersionStatus.Processing);

        doc.Delete(Now);

        Assert.Equal(DocumentVersionStatus.Deleting, v.Status);
    }

    [Fact]
    public void Delete_SoftDeletes_AndMovesFinishedVersionsToDeleting()
    {
        var doc = NewDoc();
        var uploaded = AddUploaded(doc);
        var failed = doc.AddVersion("b.pdf", DetectedFileType.Pdf, "k2", Now);
        doc.MarkVersionUploading(failed.Id);
        doc.MarkVersionFailed(failed.Id, "corrupt");
        var uploading = doc.AddVersion("c.pdf", DetectedFileType.Pdf, "k3", Now);
        doc.MarkVersionUploading(uploading.Id);
        var pending = doc.AddVersion("d.pdf", DetectedFileType.Pdf, "k4", Now);

        Assert.Throws<DomainException>(() => doc.Delete(DateTime.Now));
        Assert.False(doc.IsDeleted);
        Assert.Equal(DocumentVersionStatus.Uploaded, uploaded.Status);

        doc.Delete(Now);

        Assert.True(doc.IsDeleted);
        Assert.Equal(Now, doc.DeletedAt);
        Assert.Equal(DocumentVersionStatus.Deleting, uploaded.Status);
        Assert.Equal(DocumentVersionStatus.Deleting, failed.Status);
        Assert.Equal(DocumentVersionStatus.Uploading, uploading.Status); // cannot transition; purged with the document
        Assert.Equal(DocumentVersionStatus.Pending, pending.Status);
        Assert.Throws<DomainException>(() => doc.Delete(Now));
    }

    [Fact]
    public void Document_IsSoftDeletable_AndRespectsUtcRule()
    {
        var doc = NewDoc();
        Assert.Throws<DomainException>(() => doc.MarkDeleted(DateTime.Now));
        doc.MarkDeleted(Now);
        Assert.True(doc.IsDeleted);
        Assert.Equal(Now, doc.DeletedAt);
        Assert.Throws<DomainException>(() => doc.MarkDeleted(Now));
    }
}
