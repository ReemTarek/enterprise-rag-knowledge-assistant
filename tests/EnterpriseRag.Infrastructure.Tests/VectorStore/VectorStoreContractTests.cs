using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Rag;
using EnterpriseRag.Application.Tests.Fakes;
using EnterpriseRag.Infrastructure.VectorStore;
using EnterpriseRag.Shared.Options;
using Microsoft.Extensions.Logging.Abstractions;

namespace EnterpriseRag.Infrastructure.Tests.VectorStore;

/// <summary>
/// The behaviour every <see cref="IVectorStore"/> must have. It runs against the in-memory fake (always) and against a real
/// Qdrant, so a green pair proves the fake is a faithful stand-in for the application tests.
/// </summary>
public abstract class VectorStoreContractTests : IAsyncLifetime
{
    protected const int Dims = 8;

    private readonly string _collection = "t_" + Guid.NewGuid().ToString("N");
    private readonly FakeEmbeddingService _embedder = new(Dims);

    protected abstract IVectorStore CreateStore();

    protected IVectorStore Store { get; private set; } = null!;

    public Task InitializeAsync()
    {
        Store = CreateStore();
        return Task.CompletedTask;
    }

    public Task DisposeAsync() => Store.DeleteCollectionAsync(_collection, CancellationToken.None);

    private Task Ensure(int dimensions = Dims) => Store.EnsureCollectionAsync(_collection, dimensions, CancellationToken.None);

    private float[] Vector(string text) => _embedder.Embed(text);

    private static ChunkPayload Payload(Guid kb, Guid doc, Guid version, int index, string text, bool active = true, int? pageStart = null, int? pageEnd = null, string? heading = null) =>
        new(kb, doc, version, index, active, text, pageStart, pageEnd, heading);

    private VectorPoint Point(Guid kb, Guid doc, Guid version, int index, string text, bool active = true, int? pageStart = null, int? pageEnd = null, string? heading = null) =>
        new(ChunkPointId.For(version, index), Vector(text), Payload(kb, doc, version, index, text, active, pageStart, pageEnd, heading));

    private Task Upsert(params VectorPoint[] points) => Store.UpsertAsync(_collection, points, CancellationToken.None);

    private Task<IReadOnlyList<VectorHit>> Search(string query, IEnumerable<Guid> kbs, bool onlyActive = true, int limit = 10, float threshold = 0f) =>
        Store.SearchAsync(_collection, Vector(query), new VectorSearchFilter(kbs.ToList(), onlyActive), limit, threshold, CancellationToken.None);

    [Fact]
    public async Task EnsureCollection_CreatesCosineWithDimensions_AndIsIdempotent()
    {
        Assert.Null(await Store.GetCollectionAsync(_collection, CancellationToken.None));

        await Ensure();
        await Ensure();

        var info = await Store.GetCollectionAsync(_collection, CancellationToken.None);
        Assert.NotNull(info);
        Assert.Equal(Dims, info.Dimensions);
        Assert.Equal("Cosine", info.Distance, ignoreCase: true);
        Assert.Equal(0, info.PointCount);
    }

    [Fact]
    public async Task EnsureCollection_WithOtherDimensions_Throws()
    {
        await Ensure();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Ensure(Dims + 1));

        Assert.Equal("vector_collection_mismatch", ex.Message);
    }

    [Fact]
    public async Task Upsert_SamePointIdTwice_LeavesOnePoint()
    {
        await Ensure();
        var (kb, doc, version) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());

        await Upsert(Point(kb, doc, version, 0, "first text"), Point(kb, doc, version, 1, "second text"));
        await Upsert(Point(kb, doc, version, 0, "first text rewritten"), Point(kb, doc, version, 1, "second text"));

        Assert.Equal(2, await Store.CountByVersionAsync(_collection, version, CancellationToken.None));
        Assert.Equal(2, (await Store.GetCollectionAsync(_collection, CancellationToken.None))!.PointCount);
        var hits = await Search("first text rewritten", [kb]);
        Assert.Contains(hits, h => h.Payload.Text == "first text rewritten");
        Assert.DoesNotContain(hits, h => h.Payload.Text == "first text");
    }

    [Fact]
    public async Task Upsert_ArabicGermanAndEmojiText_RoundTripsExactly()
    {
        await Ensure();
        var (kb, doc, version) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        string[] texts =
        [
            "يحق لكل موظف ثلاثون يومًا من الإجازة السنوية المدفوعة",
            "Größe, Straße und Übergrößen: ß ä ö ü Ä Ö Ü — „Zitat“",
            "Rocket 🚀 and family 👨‍👩‍👧 with a \"quote\", a \\ backslash,\nnewline\tand tab <think>",
        ];

        await Upsert(texts.Select((t, i) => Point(kb, doc, version, i, t)).ToArray());

        for (var i = 0; i < texts.Length; i++)
        {
            var hits = await Search(texts[i], [kb], limit: 1);
            Assert.Equal(texts[i], Assert.Single(hits).Payload.Text);
        }
    }

    [Fact]
    public async Task Search_ReturnsOnlyRequestedKnowledgeBases()
    {
        await Ensure();
        var (kbA, kbB, kbC) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await Upsert(
            Point(kbA, Guid.NewGuid(), Guid.NewGuid(), 0, "annual leave policy of A"),
            Point(kbB, Guid.NewGuid(), Guid.NewGuid(), 0, "annual leave policy of B"),
            Point(kbC, Guid.NewGuid(), Guid.NewGuid(), 0, "annual leave policy of C"));

        var onlyA = await Search("annual leave policy", [kbA]);
        var aAndC = await Search("annual leave policy", [kbA, kbC]);
        var unknown = await Search("annual leave policy", [Guid.NewGuid()]);

        Assert.Equal([kbA], onlyA.Select(h => h.Payload.KnowledgeBaseId));
        Assert.Equal(new[] { kbA, kbC }.Order(), aAndC.Select(h => h.Payload.KnowledgeBaseId).Order());
        Assert.Empty(unknown);
    }

    [Fact]
    public async Task Search_WithEmptyKnowledgeBaseList_ReturnsEmpty()
    {
        await Ensure();
        await Upsert(Point(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 0, "anything at all"));

        var hits = await Search("anything at all", []);

        Assert.Empty(hits); // an empty list must never mean "no filter"
    }

    [Fact]
    public async Task Search_WithWrongDimensionQuery_IsRejected()
    {
        await Ensure();
        await Upsert(Point(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 0, "text"));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Store.SearchAsync(
            _collection, new float[Dims + 2], new VectorSearchFilter([Guid.NewGuid()], true), 5, 0f, CancellationToken.None));

        Assert.Equal("vector_store_rejected", ex.Message);
    }

    [Fact]
    public async Task Search_OnlyActive_ExcludesInactivePoints()
    {
        await Ensure();
        var kb = Guid.NewGuid();
        var (activeVersion, inactiveVersion) = (Guid.NewGuid(), Guid.NewGuid());
        await Upsert(
            Point(kb, Guid.NewGuid(), activeVersion, 0, "travel expenses policy active"),
            Point(kb, Guid.NewGuid(), inactiveVersion, 0, "travel expenses policy inactive", active: false));

        var onlyActive = await Search("travel expenses policy", [kb], onlyActive: true);
        var all = await Search("travel expenses policy", [kb], onlyActive: false);

        Assert.Equal([activeVersion], onlyActive.Select(h => h.Payload.VersionId));
        Assert.Equal(2, all.Count);
    }

    [Fact]
    public async Task SetActive_FlipsAllPointsOfAVersion()
    {
        await Ensure();
        var (kb, doc, version, otherVersion) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await Upsert(
            Point(kb, doc, version, 0, "security policy part one"),
            Point(kb, doc, version, 1, "security policy part two"),
            Point(kb, doc, otherVersion, 0, "security policy of the other version"));

        await Store.SetActiveAsync(_collection, version, false, CancellationToken.None);
        var afterOff = await Search("security policy", [kb]);
        await Store.SetActiveAsync(_collection, version, true, CancellationToken.None);
        var afterOn = await Search("security policy", [kb]);

        Assert.Equal([otherVersion], afterOff.Select(h => h.Payload.VersionId));
        Assert.Equal(3, afterOn.Count);
    }

    [Fact]
    public async Task Search_AppliesScoreThreshold_AndOrdersByScoreDescending()
    {
        await Ensure();
        var (kb, doc, version) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        // Explicit vectors with known cosine to the query [1,0,...]: 1.0, 0.8, 0.5, 0.0 (inserted out of order).
        float[] Axis(float x, float y) => [x, y, 0, 0, 0, 0, 0, 0];
        VectorPoint At(int index, float[] vector) => new(ChunkPointId.For(version, index), vector, Payload(kb, doc, version, index, "score " + index));
        await Upsert(At(2, Axis(0.5f, 0.8660254f)), At(0, Axis(1f, 0f)), At(3, Axis(0f, 1f)), At(1, Axis(0.8f, 0.6f)));
        var filter = new VectorSearchFilter([kb], true);

        var all = await Store.SearchAsync(_collection, Axis(1f, 0f), filter, 10, 0.1f, CancellationToken.None);
        var strict = await Store.SearchAsync(_collection, Axis(1f, 0f), filter, 10, 0.7f, CancellationToken.None);

        Assert.Equal([0, 1, 2], all.Select(h => h.Payload.ChunkIndex)); // best first; the 0.0 point is below 0.1
        Assert.Equal(1f, all[0].Score, 0.001f);
        Assert.Equal(0.8f, all[1].Score, 0.001f);
        Assert.Equal(0.5f, all[2].Score, 0.001f);
        Assert.Equal([0, 1], strict.Select(h => h.Payload.ChunkIndex));
    }

    [Fact]
    public async Task Search_RespectsLimit()
    {
        await Ensure();
        var (kb, doc, version) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await Upsert(Enumerable.Range(0, 6).Select(i => Point(kb, doc, version, i, "shared words " + i)).ToArray());

        Assert.Equal(3, (await Search("shared words", [kb], limit: 3)).Count);
    }

    [Fact]
    public async Task Search_ReturnsPayloadTextPagesAndHeading()
    {
        await Ensure();
        var (kb, doc, version) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await Upsert(
            Point(kb, doc, version, 0, "pdf chunk with pages", pageStart: 3, pageEnd: 4, heading: "2.1 Leave"),
            Point(kb, doc, version, 1, "plain text chunk without location"));

        var hits = await Search("pdf chunk with pages", [kb]);

        var pdf = hits.Single(h => h.Payload.ChunkIndex == 0);
        Assert.Equal(ChunkPointId.For(version, 0), pdf.Id);
        Assert.Equal(new ChunkPayload(kb, doc, version, 0, true, "pdf chunk with pages", 3, 4, "2.1 Leave"), pdf.Payload);
        var plain = hits.Single(h => h.Payload.ChunkIndex == 1);
        Assert.Null(plain.Payload.PageStart);
        Assert.Null(plain.Payload.PageEnd);
        Assert.Null(plain.Payload.Heading);
    }

    [Fact]
    public async Task DeleteByVersion_RemovesOnlyThatVersion()
    {
        await Ensure();
        var (kb, doc, v1, v2) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await Upsert(Point(kb, doc, v1, 0, "old version"), Point(kb, doc, v1, 1, "old version two"), Point(kb, doc, v2, 0, "new version"));

        await Store.DeleteByVersionAsync(_collection, v1, CancellationToken.None);

        Assert.Equal(0, await Store.CountByVersionAsync(_collection, v1, CancellationToken.None));
        Assert.Equal(1, await Store.CountByVersionAsync(_collection, v2, CancellationToken.None));
    }

    [Fact]
    public async Task DeleteByDocument_RemovesAllItsVersions()
    {
        await Ensure();
        var (kb, docA, docB) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        var (a1, a2, b1) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await Upsert(Point(kb, docA, a1, 0, "a one"), Point(kb, docA, a2, 0, "a two"), Point(kb, docB, b1, 0, "b one"));

        await Store.DeleteByDocumentAsync(_collection, docA, CancellationToken.None);

        Assert.Equal(0, await Store.CountByVersionAsync(_collection, a1, CancellationToken.None));
        Assert.Equal(0, await Store.CountByVersionAsync(_collection, a2, CancellationToken.None));
        Assert.Equal(1, await Store.CountByVersionAsync(_collection, b1, CancellationToken.None));
    }

    [Fact]
    public async Task CountByVersion_MatchesUpserted()
    {
        await Ensure();
        var (kb, doc, version) = (Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid());
        await Upsert(Enumerable.Range(0, 7).Select(i => Point(kb, doc, version, i, "chunk number " + i)).ToArray());

        Assert.Equal(7, await Store.CountByVersionAsync(_collection, version, CancellationToken.None));
        Assert.Equal(0, await Store.CountByVersionAsync(_collection, Guid.NewGuid(), CancellationToken.None));
    }

    [Fact]
    public async Task DeleteCollection_Then_GetCollectionReturnsNull()
    {
        await Ensure();

        await Store.DeleteCollectionAsync(_collection, CancellationToken.None);

        Assert.Null(await Store.GetCollectionAsync(_collection, CancellationToken.None));
        await Store.DeleteCollectionAsync(_collection, CancellationToken.None); // deleting a missing collection is a no-op
    }

    [Fact]
    public async Task Upsert_WithWrongDimension_Throws_WithoutVectorOrTextInMessage()
    {
        await Ensure();
        var bad = new VectorPoint(Guid.NewGuid(), new float[Dims + 2], Payload(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 0, "SECRET-TEXT-123"));

        var ex = await Assert.ThrowsAnyAsync<Exception>(() => Upsert(bad));

        Assert.IsType<InvalidOperationException>(ex);
        Assert.DoesNotContain("SECRET-TEXT-123", ex.ToString());
    }

    [Fact]
    public async Task OperationsOnAMissingCollection_AreSafe()
    {
        // Qdrant volume reset: reads fail with a stable code, cleanups are no-ops.
        var version = Guid.NewGuid();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => Search("anything", [Guid.NewGuid()]));
        Assert.Equal("vector_collection_missing", ex.Message);
        Assert.Equal(0, await Store.CountByVersionAsync(_collection, version, CancellationToken.None));
        await Store.DeleteByVersionAsync(_collection, version, CancellationToken.None);
        await Store.DeleteByDocumentAsync(_collection, Guid.NewGuid(), CancellationToken.None);
    }
}

public sealed class InMemoryVectorStoreContractTests : VectorStoreContractTests
{
    protected override IVectorStore CreateStore() => new InMemoryVectorStore();
}

[Collection(QdrantCollection.Name)]
public sealed class QdrantVectorStoreContractTests(QdrantFixture qdrant) : VectorStoreContractTests
{
    protected override IVectorStore CreateStore() =>
        new QdrantVectorStore(
            new HttpClient { BaseAddress = qdrant.BaseUri, Timeout = Timeout.InfiniteTimeSpan },
            new QdrantOptions { BaseUrl = qdrant.BaseUri.ToString() },
            NullLogger<QdrantVectorStore>.Instance);
}
