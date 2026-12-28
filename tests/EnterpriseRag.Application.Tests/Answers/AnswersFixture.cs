using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Answers;
using EnterpriseRag.Application.Indexing;
using EnterpriseRag.Application.Rag;
using EnterpriseRag.Application.Tests.Fakes;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Domain.Identity;
using EnterpriseRag.Domain.KnowledgeBases;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Application.Tests.Answers;

/// <summary>
/// Vector store spy: remembers every search (collection, filter, limit, threshold) and can inject hits the real store would not return
/// (a corrupt payload, a stale index) to prove retrieval does not trust the index.
/// </summary>
public sealed class SpyVectorStore(IVectorStore inner) : IVectorStore
{
    public List<(string Collection, VectorSearchFilter Filter, int Limit, float Threshold)> Searches { get; } = [];

    /// <summary>When set, replaces the hits the inner store returns (receives them).</summary>
    public Func<IReadOnlyList<VectorHit>, IReadOnlyList<VectorHit>>? Rewrite { get; set; }

    public Task EnsureCollectionAsync(string collection, int dimensions, CancellationToken ct) => inner.EnsureCollectionAsync(collection, dimensions, ct);

    public Task<VectorCollectionInfo?> GetCollectionAsync(string collection, CancellationToken ct) => inner.GetCollectionAsync(collection, ct);

    public Task UpsertAsync(string collection, IReadOnlyList<VectorPoint> points, CancellationToken ct) => inner.UpsertAsync(collection, points, ct);

    public async Task<IReadOnlyList<VectorHit>> SearchAsync(
        string collection, float[] vector, VectorSearchFilter filter, int limit, float scoreThreshold, CancellationToken ct)
    {
        Searches.Add((collection, filter, limit, scoreThreshold));
        var hits = await inner.SearchAsync(collection, vector, filter, limit, scoreThreshold, ct);
        return Rewrite is null ? hits : Rewrite(hits);
    }

    public Task SetActiveAsync(string collection, Guid versionId, bool isActive, CancellationToken ct) => inner.SetActiveAsync(collection, versionId, isActive, ct);

    public Task<long> CountByVersionAsync(string collection, Guid versionId, CancellationToken ct) => inner.CountByVersionAsync(collection, versionId, ct);

    public Task DeleteByVersionAsync(string collection, Guid versionId, CancellationToken ct) => inner.DeleteByVersionAsync(collection, versionId, ct);

    public Task DeleteByDocumentAsync(string collection, Guid documentId, CancellationToken ct) => inner.DeleteByDocumentAsync(collection, documentId, ct);

    public Task DeleteCollectionAsync(string collection, CancellationToken ct) => inner.DeleteCollectionAsync(collection, ct);
}

/// <summary>Shared arrangement of the Answers tests: users, knowledge bases, documents indexed through the real handler, retrieval and answer wiring.</summary>
public class AnswersFixture
{
    public readonly TestHarness H = new();
    public readonly InMemoryVectorStore Store = new();
    public readonly SpyVectorStore Vectors;
    public readonly FakeDocumentProcessor Processor = new();
    public readonly OllamaOptions Ollama = new() { EmbeddingModel = "fake-embedding", EmbeddingDimensions = 64 };
    public readonly RagOptions Rag = new() { TopK = 3, ScoreThreshold = 0.2f, ChunkSize = 700, ChunkOverlap = 100, OverfetchMultiplier = 4, MaxCandidates = 50 };
    public readonly IngestionOptions Ingestion = new() { BatchSize = 8, MaxAttempts = 3 };
    public readonly FakeEmbeddingService Embeddings = new(64);
    public readonly ScriptedChatService Chat = new();
    public readonly User Owner;
    public readonly KnowledgeBase Kb;

    public AnswersFixture()
    {
        Vectors = new SpyVectorStore(Store);
        Owner = H.AddUser("owner@example.com", "Owner");
        Kb = H.AddKnowledgeBase("Docs", Owner.Id);
        H.SignInAs(Owner);
    }

    public IndexConfigurationService Indexes() => new(H.Db, H.Query, Vectors, Ollama, Rag, H.Clock, H.Audit);

    public IndexDocumentVersionHandler Indexer() =>
        new(H.Db, H.Query, Indexes(), Processor, Embeddings, Vectors, H.Storage, Rag, Ingestion, H.Clock, H.Audit);

    public RetrievalService Retrieval() => new(H.Db, H.Query, Embeddings, Vectors, Indexes(), Rag, H.Policy);

    public AnswerQuestionHandler Answers(PromptBuilder? prompts = null) =>
        new(H.Policy, Retrieval(), prompts ?? new PromptBuilder(), Chat, Rag, H.Audit);

    public Document Doc(Guid id) => H.Db.AllDocuments.Single(d => d.Id == id);

    /// <summary>A document with one version that went through the real indexing handler (Indexed, vectors active).</summary>
    public async Task<Document> IndexAsync(Guid kbId, string title, string text)
    {
        var doc = H.AddDocument(kbId, title, DocumentVersionStatus.Uploaded);
        await IndexVersionAsync(doc, doc.Versions.Single().Id, text);
        return Doc(doc.Id);
    }

    public async Task IndexVersionAsync(Document doc, Guid versionId, string text)
    {
        Processor.Result = new([new ExtractedSection(text, null, null)]);
        await Indexes().EnsureActiveAsync(CancellationToken.None);
        Doc(doc.Id).StartProcessing(versionId, H.Clock.UtcNow);
        await H.Db.SaveChangesAsync(CancellationToken.None);
        var outcome = await Indexer().HandleAsync(new IngestionJob(doc.KnowledgeBaseId, doc.Id, versionId, Doc(doc.Id).Versions.Single(v => v.Id == versionId).ProcessingAttempts), CancellationToken.None);
        Assert.Equal(IndexOutcomeKind.Indexed, outcome.Kind);
    }

    /// <summary>Writes one ACTIVE point straight into the active collection, as a crash or a stale index could leave it.</summary>
    public async Task PutPointAsync(Document doc, Guid versionId, string text, int chunkIndex = 0, bool active = true, Guid? payloadKb = null)
    {
        var index = await Indexes().GetActiveAsync(CancellationToken.None);
        await Store.UpsertAsync(index.Collection,
            [new VectorPoint(ChunkPointId.For(versionId, chunkIndex + 100), Embeddings.Embed(text),
                new ChunkPayload(payloadKb ?? doc.KnowledgeBaseId, doc.Id, versionId, chunkIndex + 100, active, text, null, null, "Stale heading"))],
            CancellationToken.None);
    }

    public User AddMember(KnowledgeBase kb, string email, KnowledgeBaseRole role)
    {
        var user = H.AddUser(email, email);
        kb.AddMember(user.Id, role);
        return user;
    }
}
