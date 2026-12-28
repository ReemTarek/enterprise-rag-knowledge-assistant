using EnterpriseRag.Domain.Common;
using EnterpriseRag.Domain.Documents;
using Xunit;

namespace EnterpriseRag.Domain.Tests.Documents;

public class DocumentIndexingTests
{
    private static readonly DateTime Now = new(2026, 12, 28, 10, 0, 0, DateTimeKind.Utc);
    private static readonly Guid ConfigId = Guid.NewGuid();

    private static Document NewDoc() => Document.Create(Guid.NewGuid(), "Title", Guid.NewGuid());

    private static DocumentVersion AddUploaded(Document doc)
    {
        var v = doc.AddVersion("a.pdf", DetectedFileType.Pdf, "key/" + Guid.NewGuid(), Now);
        doc.MarkVersionUploading(v.Id);
        doc.MarkVersionUploaded(v.Id, new string('a', 64), 10);
        return v;
    }

    private static DocumentVersion AddProcessing(Document doc)
    {
        var v = AddUploaded(doc);
        doc.StartProcessing(v.Id, Now);
        return v;
    }

    [Fact]
    public void StartProcessing_FromUploadedOrFailed_IncrementsAttempts_AndSetsStart()
    {
        var doc = NewDoc();
        var v = AddUploaded(doc);
        Assert.Equal(0, v.ProcessingAttempts);

        doc.StartProcessing(v.Id, Now);

        Assert.Equal(DocumentVersionStatus.Processing, v.Status);
        Assert.Equal(1, v.ProcessingAttempts);
        Assert.Equal(Now, v.ProcessingStartedAt);
        Assert.Null(v.ErrorCode);
        Assert.Null(v.NextAttemptAt);

        doc.FailProcessing(v.Id, "embedding_unavailable", Now.AddSeconds(30));
        var later = Now.AddMinutes(5);
        doc.StartProcessing(v.Id, later);

        Assert.Equal(DocumentVersionStatus.Processing, v.Status);
        Assert.Equal(2, v.ProcessingAttempts);
        Assert.Equal(later, v.ProcessingStartedAt);
        Assert.Null(v.ErrorCode);
        Assert.Null(v.NextAttemptAt);
    }

    [Fact]
    public void StartProcessing_FromIndexedOrDeleting_Throws()
    {
        var indexed = NewDoc();
        var iv = AddProcessing(indexed);
        indexed.MarkVersionIndexed(iv.Id, ConfigId, 3);
        Assert.Throws<DomainException>(() => indexed.StartProcessing(iv.Id, Now));

        var deleting = NewDoc();
        var dv = AddUploaded(deleting);
        deleting.Delete(Now);
        Assert.Equal(DocumentVersionStatus.Deleting, dv.Status);
        Assert.Throws<DomainException>(() => deleting.StartProcessing(dv.Id, Now));
        Assert.Equal(0, dv.ProcessingAttempts);
    }

    [Fact]
    public void StartProcessing_OfAFailedUpload_WithoutContentHash_Throws()
    {
        var doc = NewDoc();
        var v = doc.AddVersion("a.pdf", DetectedFileType.Pdf, "k", Now);
        doc.MarkVersionUploading(v.Id);
        doc.MarkVersionFailed(v.Id, "corrupt");

        Assert.Throws<DomainException>(() => doc.StartProcessing(v.Id, Now));
        Assert.Equal(DocumentVersionStatus.Failed, v.Status);
    }

    [Fact]
    public void StartProcessing_RequiresUtc()
    {
        var doc = NewDoc();
        var v = AddUploaded(doc);
        Assert.Throws<DomainException>(() => doc.StartProcessing(v.Id, DateTime.SpecifyKind(Now, DateTimeKind.Unspecified)));
    }

    [Fact]
    public void MarkVersionIndexed_ReturnsPreviousPointer_AndMovesForwardOnly()
    {
        var doc = NewDoc();
        var v1 = AddProcessing(doc);
        var v2 = AddProcessing(doc);

        // The newer version finishes first: the pointer moves to it, there was nothing before.
        Assert.Null(doc.MarkVersionIndexed(v2.Id, ConfigId, 4));
        Assert.Equal(v2.Id, doc.IndexedVersionId);
        Assert.Equal(DocumentVersionStatus.Indexed, v2.Status);
        Assert.Equal(ConfigId, v2.IndexConfigurationId);
        Assert.Equal(4, v2.ChunkCount);

        // The older one finishes later: it is Indexed but the pointer stays on v2 and nothing is reported as superseded.
        Assert.Null(doc.MarkVersionIndexed(v1.Id, ConfigId, 2));
        Assert.Equal(v2.Id, doc.IndexedVersionId);
        Assert.Equal(DocumentVersionStatus.Indexed, v1.Status);

        // A newer version moves it forward and reports the one it replaced.
        var v3 = AddProcessing(doc);
        Assert.Equal(v2.Id, doc.MarkVersionIndexed(v3.Id, ConfigId, 1));
        Assert.Equal(v3.Id, doc.IndexedVersionId);
    }

    [Fact]
    public void MarkVersionIndexed_ValidatesAndRequiresProcessing()
    {
        var doc = NewDoc();
        var uploaded = AddUploaded(doc);
        Assert.Throws<DomainException>(() => doc.MarkVersionIndexed(uploaded.Id, ConfigId, 1));

        var processing = AddProcessing(doc);
        Assert.Throws<DomainException>(() => doc.MarkVersionIndexed(processing.Id, ConfigId, 0));
        Assert.Throws<DomainException>(() => doc.MarkVersionIndexed(processing.Id, Guid.Empty, 1));
        Assert.Equal(DocumentVersionStatus.Processing, processing.Status);
    }

    [Fact]
    public void MarkVersionIndexed_StoresAWarningCode_AndClearsErrors()
    {
        var doc = NewDoc();
        var v = AddProcessing(doc);
        doc.MarkVersionIndexed(v.Id, ConfigId, 2, "arabic_pdf_low_quality");

        Assert.Equal("arabic_pdf_low_quality", v.WarningCode);
        Assert.Null(v.ErrorCode);
        Assert.Throws<DomainException>(() => doc.MarkVersionIndexed(AddProcessing(doc).Id, ConfigId, 1, "Not A Code!"));
    }

    [Fact]
    public void FailProcessing_SetsCodeAndNextAttempt()
    {
        var doc = NewDoc();
        var v = AddProcessing(doc);
        var next = Now.AddSeconds(30);

        doc.FailProcessing(v.Id, "embedding_unavailable", next);

        Assert.Equal(DocumentVersionStatus.Failed, v.Status);
        Assert.Equal("embedding_unavailable", v.ErrorCode);
        Assert.Equal(next, v.NextAttemptAt);

        var permanent = AddProcessing(doc);
        doc.FailProcessing(permanent.Id, "no_text", null);
        Assert.Null(permanent.NextAttemptAt);
        Assert.Equal("no_text", permanent.ErrorCode);
    }

    [Fact]
    public void FailProcessing_RejectsBadCodes_AndNonProcessingVersions()
    {
        var doc = NewDoc();
        var uploaded = AddUploaded(doc);
        Assert.Throws<DomainException>(() => doc.FailProcessing(uploaded.Id, "no_text", null));

        var processing = AddProcessing(doc);
        Assert.Throws<DomainException>(() => doc.FailProcessing(processing.Id, "Has Spaces", null));
        Assert.Throws<DomainException>(() => doc.FailProcessing(processing.Id, "", null));
        Assert.Equal(DocumentVersionStatus.Processing, processing.Status);
    }

    [Fact]
    public void FailProcessing_KeepsTheIndexedPointer_OfAnOlderIndexedVersion()
    {
        var doc = NewDoc();
        var v1 = AddProcessing(doc);
        doc.MarkVersionIndexed(v1.Id, ConfigId, 2);
        var v2 = AddProcessing(doc);

        doc.FailProcessing(v2.Id, "no_text", null);

        Assert.Equal(v1.Id, doc.IndexedVersionId);
        Assert.Equal(DocumentVersionStatus.Indexed, v1.Status);
    }

    [Fact]
    public void TouchProcessing_MovesTheStartForward_OnlyWhileProcessing()
    {
        var doc = NewDoc();
        var v = AddProcessing(doc);
        doc.TouchProcessing(v.Id, Now.AddMinutes(3));
        Assert.Equal(Now.AddMinutes(3), v.ProcessingStartedAt);

        doc.MarkVersionIndexed(v.Id, ConfigId, 1);
        Assert.Throws<DomainException>(() => doc.TouchProcessing(v.Id, Now.AddMinutes(4)));
    }

    [Fact]
    public void RejectDuplicateContent_FromUploaded_FailsTerminally_WithoutCountingAnAttempt()
    {
        var doc = NewDoc();
        var v = AddUploaded(doc);

        doc.RejectDuplicateContent(v.Id, "duplicate_content");

        Assert.Equal(DocumentVersionStatus.Failed, v.Status);
        Assert.Equal("duplicate_content", v.ErrorCode);
        Assert.Null(v.NextAttemptAt);
        Assert.Equal(0, v.ProcessingAttempts);
    }

    [Fact]
    public void RejectDuplicateContent_FromTransientlyFailed_RemovesTheRetry()
    {
        var doc = NewDoc();
        var v = AddProcessing(doc);
        doc.FailProcessing(v.Id, "embedding_unavailable", Now.AddSeconds(30));

        doc.RejectDuplicateContent(v.Id, "duplicate_content");

        Assert.Equal("duplicate_content", v.ErrorCode);
        Assert.Null(v.NextAttemptAt);
        Assert.Equal(1, v.ProcessingAttempts);
    }

    [Fact]
    public void RejectDuplicateContent_FromProcessingOrIndexed_Throws()
    {
        var doc = NewDoc();
        var processing = AddProcessing(doc);
        Assert.Throws<DomainException>(() => doc.RejectDuplicateContent(processing.Id, "duplicate_content"));
        doc.MarkVersionIndexed(processing.Id, ConfigId, 1);
        Assert.Throws<DomainException>(() => doc.RejectDuplicateContent(processing.Id, "duplicate_content"));
        Assert.Throws<DomainException>(() => doc.RejectDuplicateContent(processing.Id, "Not A Code"));
    }

    [Fact]
    public void MarkVersionReindexed_MovesAnIndexedVersionToTheNewConfiguration_AndNothingElse()
    {
        var doc = NewDoc();
        var v = AddProcessing(doc);
        doc.MarkVersionIndexed(v.Id, ConfigId, 4);
        var next = Guid.NewGuid();

        doc.MarkVersionReindexed(v.Id, next);

        Assert.Equal(next, v.IndexConfigurationId);
        Assert.Equal((DocumentVersionStatus.Indexed, 4, v.Id), (v.Status, v.ChunkCount, doc.IndexedVersionId));
        var uploaded = AddUploaded(doc);
        Assert.Throws<DomainException>(() => doc.MarkVersionReindexed(uploaded.Id, next));
    }

    [Fact]
    public void FailIndexedVersion_FromIndexed_FailsTerminally_WithoutARetry()
    {
        var doc = NewDoc();
        var v = AddProcessing(doc);
        doc.MarkVersionIndexed(v.Id, ConfigId, 3);

        doc.FailIndexedVersion(v.Id, "extraction_failed");

        Assert.Equal(DocumentVersionStatus.Failed, v.Status);
        Assert.Equal("extraction_failed", v.ErrorCode);
        Assert.Null(v.NextAttemptAt);
    }

    [Theory]
    [InlineData("Uploaded")]
    [InlineData("Processing")]
    public void FailIndexedVersion_FromAnythingButIndexed_Throws(string state)
    {
        var doc = NewDoc();
        var v = state == "Uploaded" ? AddUploaded(doc) : AddProcessing(doc);

        Assert.Throws<DomainException>(() => doc.FailIndexedVersion(v.Id, "extraction_failed"));
    }

    [Fact]
    public void FailIndexedVersion_RejectsAnUnsafeCode()
    {
        var doc = NewDoc();
        var v = AddProcessing(doc);
        doc.MarkVersionIndexed(v.Id, ConfigId, 3);

        Assert.Throws<DomainException>(() => doc.FailIndexedVersion(v.Id, "Bad Code!"));
    }
}
