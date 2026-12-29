using EnterpriseRag.Domain.Common;
using EnterpriseRag.Domain.Indexing;

namespace EnterpriseRag.Domain.Tests.Indexing;

public sealed class DocumentChunkTests
{
    private static readonly string Sha = new('a', 64);

    private static DocumentChunk Create(int index = 0, int tokens = 10, int? pageStart = null, int? pageEnd = null, string? heading = null, string? sha = null) =>
        DocumentChunk.Create(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), index, tokens, pageStart, pageEnd, heading, sha ?? Sha);

    [Fact]
    public void Create_StoresMetadataOnly()
    {
        var kb = Guid.NewGuid();
        var doc = Guid.NewGuid();
        var version = Guid.NewGuid();
        var config = Guid.NewGuid();

        var chunk = DocumentChunk.Create(kb, doc, version, config, 3, 120, 2, 4, "Heading", Sha);

        Assert.Equal((kb, doc, version, config), (chunk.KnowledgeBaseId, chunk.DocumentId, chunk.VersionId, chunk.IndexConfigurationId));
        Assert.Equal((3, 120, 2, 4, "Heading", Sha), (chunk.ChunkIndex, chunk.TokenCount, chunk.PageStart, chunk.PageEnd, chunk.Heading, chunk.TextSha256));
        Assert.DoesNotContain(typeof(DocumentChunk).GetProperties(), p => p.Name.Contains("Text", StringComparison.Ordinal) && p.Name != nameof(DocumentChunk.TextSha256));
    }

    [Theory]
    [InlineData(-1, 1)]
    [InlineData(0, 0)]
    [InlineData(0, -5)]
    public void Create_RejectsInvalidIndexOrTokenCount(int index, int tokens) =>
        Assert.Throws<DomainException>(() => Create(index, tokens));

    [Theory]
    [InlineData(0, 1)]
    [InlineData(3, 2)]
    public void Create_RejectsInvalidPageRange(int start, int end) =>
        Assert.Throws<DomainException>(() => Create(pageStart: start, pageEnd: end));

    [Theory]
    [InlineData("")]
    [InlineData("abc")]
    [InlineData("ZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZZ")]
    public void Create_RejectsAMalformedHash(string sha) =>
        Assert.Throws<DomainException>(() => Create(sha: sha));

    [Fact]
    public void Create_RejectsAnOverlongHeading() =>
        Assert.Throws<DomainException>(() => Create(heading: new string('h', DocumentChunk.MaxHeadingLength + 1)));
}
