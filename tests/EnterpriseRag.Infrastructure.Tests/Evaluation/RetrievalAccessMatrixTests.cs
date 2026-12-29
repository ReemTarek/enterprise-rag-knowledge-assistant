using System.Text;
using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Answers;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Indexing;
using EnterpriseRag.Application.Security;
using EnterpriseRag.Application.Tests.Fakes;
using EnterpriseRag.Domain.Identity;
using EnterpriseRag.Domain.Indexing;
using EnterpriseRag.Domain.KnowledgeBases;
using EnterpriseRag.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseRag.Infrastructure.Tests.Evaluation;

/// <summary>Counts every search and remembers its filter, so a test can prove nothing is ever searched without a knowledge base filter.</summary>
public sealed class RecordingVectorStore(IVectorStore inner) : IVectorStore
{
    public List<(string Collection, VectorSearchFilter Filter)> Searches { get; } = [];

    public Task EnsureCollectionAsync(string collection, int dimensions, CancellationToken ct) => inner.EnsureCollectionAsync(collection, dimensions, ct);

    public Task<VectorCollectionInfo?> GetCollectionAsync(string collection, CancellationToken ct) => inner.GetCollectionAsync(collection, ct);

    public Task UpsertAsync(string collection, IReadOnlyList<VectorPoint> points, CancellationToken ct) => inner.UpsertAsync(collection, points, ct);

    public Task<IReadOnlyList<VectorHit>> SearchAsync(string collection, float[] vector, VectorSearchFilter filter, int limit, float scoreThreshold, CancellationToken ct)
    {
        lock (Searches)
        {
            Searches.Add((collection, filter));
        }

        return inner.SearchAsync(collection, vector, filter, limit, scoreThreshold, ct);
    }

    public Task SetActiveAsync(string collection, Guid versionId, bool isActive, CancellationToken ct) => inner.SetActiveAsync(collection, versionId, isActive, ct);

    public Task<long> CountByVersionAsync(string collection, Guid versionId, CancellationToken ct) => inner.CountByVersionAsync(collection, versionId, ct);

    public Task DeleteByVersionAsync(string collection, Guid versionId, CancellationToken ct) => inner.DeleteByVersionAsync(collection, versionId, ct);

    public Task DeleteByDocumentAsync(string collection, Guid documentId, CancellationToken ct) => inner.DeleteByDocumentAsync(collection, documentId, ct);

    public Task DeleteCollectionAsync(string collection, CancellationToken ct) => inner.DeleteCollectionAsync(collection, ct);
}

/// <summary>
/// "Can this caller see this chunk?" on a REAL SQL Server and a REAL Qdrant (Testcontainers), through the real handlers and adapters
/// (upload, claim, extraction, chunking, upsert, retrieval with SQL re-validation, answer). Only the embedding model (deterministic
/// hash vectors) and the chat model (scripted) are fakes. KB1 and KB2 hold near-identical documents that differ by one marker word, so
/// a leak between them shows up as the other marker.
/// </summary>
[Collection(RagInfraCollection.Name)]
public sealed class RetrievalAccessMatrixTests(RagInfraFixture infra)
{
    private const string Question = "How many vacation days do employees receive per year?";
    private const string Marker1 = "alphamarker7131";
    private const string Marker2 = "bravomarker9242";

    private static byte[] Text(string marker, string days = "twenty five") =>
        Encoding.UTF8.GetBytes($"Vacation policy. Employees receive {days} vacation days per year. Reference {marker}.");

    private sealed record World(
        RagStack Stack, ScriptedChatService Chat, RecordingVectorStore Vectors, Guid Owner1, Guid A, Guid B, Guid C, Guid D, Guid Admin,
        Guid Kb1, Guid Kb2, (Guid Document, Guid Version) Doc1, (Guid Document, Guid Version) Doc2) : IAsyncDisposable
    {
        public ValueTask DisposeAsync() => Stack.DisposeAsync();
    }

    private async Task<World> BuildAsync(IDictionary<string, string?>? settings = null, string model = "fake-embedding")
    {
        var chat = new ScriptedChatService { Handler = _ => "Employees receive vacation days [1]." };
        RecordingVectorStore? recording = null;
        var stack = await RagStack.CreateAsync(infra, Merge(settings, model), services =>
        {
            services.AddSingleton<IEmbeddingService>(new FakeEmbeddingService(512, model));
            services.AddSingleton<IChatCompletionService>(chat);
            var original = services.Last(d => d.ServiceType == typeof(IVectorStore));
            services.Remove(original);
            services.AddSingleton<IVectorStore>(sp => recording = new RecordingVectorStore((IVectorStore)original.ImplementationFactory!(sp)));
        });
        _ = stack.Services.GetRequiredService<IVectorStore>(); // creates the recorder
        var owner1 = await stack.CreateUserAsync("owner1");
        var a = await stack.CreateUserAsync("a");
        var b = await stack.CreateUserAsync("b");
        var c = await stack.CreateUserAsync("c");
        var d = await stack.CreateUserAsync("d");
        var admin = await stack.CreateUserAsync("admin", GlobalRole.Admin);
        var kb1 = await stack.CreateKnowledgeBaseAsync(owner1, "KB one");
        var kb2 = await stack.CreateKnowledgeBaseAsync(b, "KB two");
        await stack.AddMemberAsync(owner1, kb1, a, KnowledgeBaseRole.Viewer);
        await stack.AddMemberAsync(owner1, kb1, c, KnowledgeBaseRole.Viewer);
        await stack.AddMemberAsync(b, kb2, c, KnowledgeBaseRole.Viewer);
        var doc1 = await stack.UploadAsync(owner1, kb1, "policy.txt", Text(Marker1), "Policy one");
        var doc2 = await stack.UploadAsync(b, kb2, "policy.txt", Text(Marker2, "thirty"), "Policy two");
        var outcomes = await stack.IndexPendingAsync();
        Assert.Equal([IndexOutcomeKind.Indexed, IndexOutcomeKind.Indexed], outcomes.Select(o => o.Kind));
        return new World(stack, chat, recording!, owner1, a, b, c, d, admin, kb1, kb2, doc1, doc2);
    }

    private static Dictionary<string, string?> Merge(IDictionary<string, string?>? settings, string model)
    {
        var merged = new Dictionary<string, string?> { ["Ai:Ollama:EmbeddingModel"] = model };
        foreach (var (key, value) in settings ?? new Dictionary<string, string?>())
        {
            merged[key] = value;
        }

        return merged;
    }

    private static string AllText(IEnumerable<RetrievedChunk> chunks) => string.Join(" ", chunks.Select(c => c.Text));

    [Fact]
    public async Task Matrix_EachUserSeesOnlyEntitledKnowledgeBases()
    {
        await using var w = await BuildAsync();
        var matrix = new (Guid User, bool Admin, Guid Kb, string? Marker, string? Other)[]
        {
            (w.A, false, w.Kb1, Marker1, Marker2), (w.A, false, w.Kb2, null, null),
            (w.B, false, w.Kb1, null, null), (w.B, false, w.Kb2, Marker2, Marker1),
            (w.C, false, w.Kb1, Marker1, Marker2), (w.C, false, w.Kb2, Marker2, Marker1),
            (w.D, false, w.Kb1, null, null), (w.D, false, w.Kb2, null, null),
            (w.Admin, true, w.Kb1, null, null), (w.Admin, true, w.Kb2, null, null),
            (w.Owner1, false, w.Kb1, Marker1, Marker2), (w.Owner1, false, w.Kb2, null, null),
        };

        foreach (var (user, admin, kb, marker, other) in matrix)
        {
            var chunks = await w.Stack.RetrieveAsync(user, kb, Question, admin);
            if (marker is null)
            {
                Assert.Empty(chunks); // retrieval returns nothing for a caller who cannot read the knowledge base
                await Assert.ThrowsAsync<NotFoundException>(() => w.Stack.AskAsync(user, kb, Question, admin)); // identical not-found for everyone outside
            }
            else
            {
                Assert.NotEmpty(chunks);
                Assert.Contains(marker, AllText(chunks));
                Assert.DoesNotContain(other!, AllText(chunks));
                var answer = await w.Stack.AskAsync(user, kb, Question, admin);
                Assert.False(answer.InsufficientInformation);
                Assert.All(answer.Citations, c => Assert.Equal(kb == w.Kb1 ? w.Doc1.Document : w.Doc2.Document, c.DocumentId));
            }
        }
    }

    [Fact]
    public async Task Matrix_RemovingMembership_TakesEffectOnNextQuestion()
    {
        await using var w = await BuildAsync();
        Assert.NotEmpty(await w.Stack.RetrieveAsync(w.C, w.Kb2, Question));

        await w.Stack.RemoveMemberAsync(w.B, w.Kb2, w.C);

        Assert.Empty(await w.Stack.RetrieveAsync(w.C, w.Kb2, Question));
        await Assert.ThrowsAsync<NotFoundException>(() => w.Stack.AskAsync(w.C, w.Kb2, Question));
        Assert.Contains(Marker1, AllText(await w.Stack.RetrieveAsync(w.C, w.Kb1, Question))); // the other membership is untouched
    }

    [Fact]
    public async Task Matrix_SoftDeletingKnowledgeBase_HidesItsChunksImmediately_WhileTheVectorsStillExist()
    {
        await using var w = await BuildAsync();
        var collection = await ActiveCollectionAsync(w);
        Assert.True(await w.Vectors.CountByVersionAsync(collection, w.Doc2.Version, CancellationToken.None) > 0);

        await w.Stack.DeleteKnowledgeBaseAsync(w.B, w.Kb2);

        Assert.True(await w.Vectors.CountByVersionAsync(collection, w.Doc2.Version, CancellationToken.None) > 0, "the vectors are still in Qdrant: SQL is what hides them");
        Assert.Empty(await w.Stack.RetrieveAsync(w.C, w.Kb2, Question));
        await Assert.ThrowsAsync<NotFoundException>(() => w.Stack.AskAsync(w.B, w.Kb2, Question));
        Assert.Contains(Marker1, AllText(await w.Stack.RetrieveAsync(w.C, w.Kb1, Question)));
    }

    [Fact]
    public async Task Matrix_DeletingDocument_HidesItsChunksBeforePurge()
    {
        await using var w = await BuildAsync();
        var collection = await ActiveCollectionAsync(w);

        await w.Stack.DeleteDocumentAsync(w.Owner1, w.Kb1, w.Doc1.Document);

        Assert.True(await w.Vectors.CountByVersionAsync(collection, w.Doc1.Version, CancellationToken.None) > 0, "not purged yet");
        Assert.Empty(await w.Stack.RetrieveAsync(w.A, w.Kb1, Question));
        var answer = await w.Stack.AskAsync(w.A, w.Kb1, Question);
        Assert.True(answer.InsufficientInformation);
        Assert.Equal(0, w.Chat.CallCount);
    }

    [Fact]
    public async Task Matrix_ReplacedDocument_AnswersFromNewVersionOnly()
    {
        await using var w = await BuildAsync();
        const string newMarker = "charliemarker5513";
        await w.Stack.ReplaceAsync(w.Owner1, w.Kb1, w.Doc1.Document, "policy-v2.txt", Text(newMarker, "thirty five"));
        var outcomes = await w.Stack.IndexPendingAsync();
        Assert.Equal([IndexOutcomeKind.Indexed], outcomes.Select(o => o.Kind));

        var text = AllText(await w.Stack.RetrieveAsync(w.A, w.Kb1, Question));

        Assert.Contains(newMarker, text);
        Assert.DoesNotContain(Marker1, text);
    }

    [Fact]
    public async Task Matrix_DualActiveVersions_NeverSurfaceTheOldVersion()
    {
        await using var w = await BuildAsync();
        const string newMarker = "charliemarker5513";
        await w.Stack.ReplaceAsync(w.Owner1, w.Kb1, w.Doc1.Document, "policy-v2.txt", Text(newMarker, "thirty five"));
        await w.Stack.IndexPendingAsync();
        var collection = await ActiveCollectionAsync(w);
        // A crash between "activate the new version" and "deactivate the old one" leaves both versions flagged active in Qdrant (here the old
        // version's point is written back, flagged active).
        await w.Vectors.UpsertAsync(collection,
            [new VectorPoint(Guid.NewGuid(), new FakeEmbeddingService(512).Embed(Question),
                new ChunkPayload(w.Kb1, w.Doc1.Document, w.Doc1.Version, 0, true, $"Vacation policy. Reference {Marker1}.", null, null, null))],
            CancellationToken.None);
        var hits = await w.Vectors.SearchAsync(collection, new FakeEmbeddingService(512).Embed(Question),
            new VectorSearchFilter([w.Kb1], OnlyActive: true), 10, 0.2f, CancellationToken.None);
        Assert.Contains(hits, h => h.Payload.VersionId == w.Doc1.Version); // the trap is real: the index itself returns the old version

        var chunks = await w.Stack.RetrieveAsync(w.A, w.Kb1, Question);

        Assert.DoesNotContain(chunks, c => c.VersionId == w.Doc1.Version);
        Assert.Contains(newMarker, AllText(chunks));
        Assert.DoesNotContain(Marker1, AllText(chunks));
    }

    [Fact]
    public async Task Matrix_RebuildInProgress_KeepsAnsweringFromTheActiveIndex_AndNeverReadsTheBuildingCollection()
    {
        await using var w = await BuildAsync();
        var building = await w.Stack.AsAsync<IndexConfiguration>(null, sp => sp.GetRequiredService<IndexConfigurationService>().BeginRebuildAsync(CancellationToken.None));
        // Plant a point with another marker in the Building collection for the same knowledge base and a valid-looking version.
        var rogue = new FakeEmbeddingService(512).Embed(Question);
        await w.Vectors.UpsertAsync(building.CollectionName,
            [new VectorPoint(Guid.NewGuid(), rogue, new ChunkPayload(w.Kb1, w.Doc1.Document, w.Doc1.Version, 0, true, "rogue-text-from-building-collection", null, null, null))],
            CancellationToken.None);

        var chunks = await w.Stack.RetrieveAsync(w.A, w.Kb1, Question);

        Assert.Contains(Marker1, AllText(chunks));
        Assert.DoesNotContain("rogue-text", AllText(chunks));
        Assert.All(w.Vectors.Searches, s => Assert.NotEqual(building.CollectionName, s.Collection));
    }

    [Fact]
    public async Task Matrix_ModelChangedWhileRebuilding_RefusesInsteadOfMixingModels_ThenAnswersFromTheNewIndex_AndTheRetiredCollectionIsGone()
    {
        await using var w = await BuildAsync();
        var oldCollection = await ActiveCollectionAsync(w);
        await using var next = await RagStack.CreateAsync(infra, Merge(w.Stack.Shared, "fake-embedding-2"), services =>
        {
            services.AddSingleton<IEmbeddingService>(new FakeEmbeddingService(512, "fake-embedding-2"));
            services.AddSingleton<IChatCompletionService>(w.Chat);
        });

        // The API (and the Worker) now run with another embedding model while the active index was built with the first one.
        await Assert.ThrowsAsync<IndexMismatchException>(() => next.AskAsync(w.A, w.Kb1, Question));
        await Assert.ThrowsAsync<IndexMismatchException>(() => next.RetrieveAsync(w.A, w.Kb1, Question));

        var activated = await next.AsAsync(null, async sp => await sp.GetRequiredService<RebuildIndexHandler>().HandleAsync(CancellationToken.None));
        Assert.True(activated);

        var answer = await next.AskAsync(w.A, w.Kb1, Question);
        Assert.False(answer.InsufficientInformation);
        Assert.Contains(Marker1, AllText(await next.RetrieveAsync(w.A, w.Kb1, Question)));
        Assert.Contains(Marker2, AllText(await next.RetrieveAsync(w.C, w.Kb2, Question)));
        var retired = await next.AsAsync(null, async sp =>
            await sp.GetRequiredService<AppDbContext>().IndexConfigurations.AsNoTracking().SingleAsync(c => c.CollectionName == oldCollection));
        Assert.Equal(IndexConfigurationStatus.Retired, retired.Status);
        var rebuiltBy = new RecordingVectorStore((IVectorStore)next.Services.GetRequiredService<IVectorStore>());
        Assert.Null(await rebuiltBy.GetCollectionAsync(oldCollection, CancellationToken.None)); // the retired collection no longer exists
    }

    [Fact]
    public async Task Matrix_UserWithNoKnowledgeBases_NeverQueriesWithoutFilter()
    {
        await using var w = await BuildAsync();
        var before = w.Vectors.Searches.Count;

        Assert.Empty(await w.Stack.RetrieveAsync(w.D, w.Kb1, Question));
        Assert.Empty(await w.Stack.RetrieveAsync(w.Admin, w.Kb2, Question, admin: true));
        Assert.Empty(await w.Stack.RetrieveAsync(w.A, w.Kb2, Question)); // member of KB1 only
        await Assert.ThrowsAsync<NotFoundException>(() => w.Stack.AskAsync(w.D, w.Kb1, Question));

        Assert.Equal(before, w.Vectors.Searches.Count); // no search at all for callers outside the knowledge base
        await w.Stack.RetrieveAsync(w.C, w.Kb1, Question);
        var search = Assert.Single(w.Vectors.Searches.Skip(before));
        Assert.Equal([w.Kb1], search.Filter.KnowledgeBaseIds);
        Assert.True(search.Filter.OnlyActive);
    }

    private static Task<string> ActiveCollectionAsync(World w) =>
        w.Stack.AsAsync(null, async sp => (await sp.GetRequiredService<IndexConfigurationService>().GetActiveAsync(CancellationToken.None)).Collection);
}
