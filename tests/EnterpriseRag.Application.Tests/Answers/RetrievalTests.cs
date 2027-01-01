using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Indexing;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Domain.KnowledgeBases;

namespace EnterpriseRag.Application.Tests.Answers;

/// <summary>
/// Retrieval trusts neither the vector index nor its payload: the Qdrant filter narrows the search, and then every hit is checked
/// against SQL (document live, same knowledge base, the document's indexed version, version Indexed) before it can reach a prompt.
/// </summary>
public sealed class RetrievalTests : AnswersFixture
{
    private const string Question = "vacation days policy";

    [Fact]
    public async Task Retrieve_FilterContainsOnlyTheRequestedKnowledgeBase_EvenForMultiKbMember()
    {
        var other = H.AddKnowledgeBase("Other", Owner.Id); // the caller owns two knowledge bases
        await IndexAsync(Kb.Id, "A", "vacation days policy for staff");
        await IndexAsync(other.Id, "B", "vacation days policy for staff");

        await Retrieval().RetrieveAsync(Kb.Id, Question, CancellationToken.None);

        var search = Assert.Single(Vectors.Searches);
        Assert.Equal([Kb.Id], search.Filter.KnowledgeBaseIds);
        Assert.True(search.Filter.OnlyActive);
        Assert.Equal(Rag.ScoreThreshold, search.Threshold);
        Assert.Equal((await Indexes().GetActiveAsync(CancellationToken.None)).Collection, search.Collection); // the stored collection name
    }

    [Fact]
    public async Task Retrieve_EmbedsTheQuestionWithTheQueryPurpose()
    {
        await IndexAsync(Kb.Id, "A", "vacation days policy");
        Embeddings.Purposes.Clear();

        await Retrieval().RetrieveAsync(Kb.Id, Question, CancellationToken.None);

        Assert.Equal([EmbeddingPurpose.Query], Embeddings.Purposes);
    }

    [Fact]
    public async Task Retrieve_ReturnsTheMatchingChunkWithMetadataFromSql()
    {
        var doc = await IndexAsync(Kb.Id, "Leave policy", "vacation days policy for staff");

        var chunks = await Retrieval().RetrieveAsync(Kb.Id, Question, CancellationToken.None);

        var chunk = Assert.Single(chunks);
        Assert.Equal((doc.Id, doc.Versions.Single().Id, 1), (chunk.DocumentId, chunk.VersionId, chunk.VersionNumber));
        Assert.Equal("vacation days policy for staff", chunk.Text);
        Assert.Equal("Leave policy", chunk.DocumentTitle);
        Assert.True(chunk.Score >= Rag.ScoreThreshold);
    }

    [Fact]
    public async Task Retrieve_CarriesTheChunkIndexOfTheHit()
    {
        var doc = await IndexAsync(Kb.Id, "Leave policy", "vacation days policy for staff");
        await PutPointAsync(doc, doc.Versions.Single().Id, "vacation days policy for staff extra words", chunkIndex: 4);

        var chunks = await Retrieval().RetrieveAsync(Kb.Id, Question, CancellationToken.None);

        Assert.Contains(chunks, c => c.ChunkIndex == 104);
        Assert.Contains(chunks, c => c.ChunkIndex == 0 && c.Text == "vacation days policy for staff");
    }

    [Fact]
    public async Task Retrieve_UsesTitleFromSql_AfterRename()
    {
        var doc = await IndexAsync(Kb.Id, "Old title", "vacation days policy for staff");
        Doc(doc.Id).Rename("New title");
        await H.Db.SaveChangesAsync(CancellationToken.None);

        var chunk = Assert.Single(await Retrieval().RetrieveAsync(Kb.Id, Question, CancellationToken.None));

        Assert.Equal("New title", chunk.DocumentTitle); // the payload holds no title, so it can never be stale
    }

    [Fact]
    public async Task Retrieve_DropsHitOfDeletedDocument_EvenIfVectorRemains()
    {
        var gone = await IndexAsync(Kb.Id, "Gone", "vacation days policy secret handbook");
        var kept = await IndexAsync(Kb.Id, "Kept", "vacation days policy for staff");
        Doc(gone.Id).Delete(H.Clock.UtcNow);
        await H.Db.SaveChangesAsync(CancellationToken.None);
        var index = await Indexes().GetActiveAsync(CancellationToken.None);
        Assert.Contains(Store.Snapshot(index.Collection), p => p.Payload.DocumentId == gone.Id && p.Payload.IsActive); // still in the index

        var chunks = await Retrieval().RetrieveAsync(Kb.Id, Question, CancellationToken.None);

        Assert.All(chunks, c => Assert.Equal(kept.Id, c.DocumentId));
        Assert.NotEmpty(chunks);
    }

    [Fact]
    public async Task Retrieve_BothVersionsOfADocumentActiveInQdrant_OnlyTheSqlIndexedVersionIsReturned()
    {
        // v1 is the document's indexed version in SQL. A crash left v2's vectors active too (it never became the indexed version).
        var doc = await IndexAsync(Kb.Id, "Policy", "vacation days policy version one text");
        var v1 = doc.Versions.Single().Id;
        var v2 = Doc(doc.Id).AddVersion("policy-2.pdf", DetectedFileType.Pdf, "key/v2", H.Clock.UtcNow);
        await H.Db.SaveChangesAsync(CancellationToken.None);
        await PutPointAsync(Doc(doc.Id), v2.Id, "vacation days policy version two text", chunkIndex: 0);

        var chunks = await Retrieval().RetrieveAsync(Kb.Id, Question, CancellationToken.None);

        Assert.Equal(v1, Assert.Single(chunks).VersionId);
        Assert.Equal(2, Store.Snapshot((await Indexes().GetActiveAsync(CancellationToken.None)).Collection).Count(p => p.Payload.IsActive));
    }

    [Fact]
    public async Task Retrieve_OldVersionStillActiveAfterThePointerMoved_OnlyTheNewVersionIsReturned()
    {
        // The reverse crash: the pointer moved to v2 but v1's vectors were not switched off yet.
        var doc = await IndexAsync(Kb.Id, "Policy", "vacation days policy version one text");
        var v1 = doc.Versions.Single().Id;
        var v2 = Doc(doc.Id).AddVersion("policy-2.pdf", DetectedFileType.Pdf, "key/v2", H.Clock.UtcNow);
        Doc(doc.Id).MarkVersionUploading(v2.Id);
        Doc(doc.Id).MarkVersionUploaded(v2.Id, new string('b', 64), 10);
        H.Storage.Objects["key/v2"] = [1];
        await H.Db.SaveChangesAsync(CancellationToken.None);
        await IndexVersionAsync(Doc(doc.Id), v2.Id, "vacation days policy version two text");
        await PutPointAsync(Doc(doc.Id), v1, Question, chunkIndex: 0); // v1's vectors were left active (and rank above the new chunk)

        var chunks = await Retrieval().RetrieveAsync(Kb.Id, Question, CancellationToken.None);

        var chunk = Assert.Single(chunks);
        Assert.Equal((v2.Id, 2), (chunk.VersionId, chunk.VersionNumber));
    }

    [Fact]
    public async Task Retrieve_StaleHitsThatOutrankValidOnes_DoNotCrowdThemOut_BecauseOfOverFetch()
    {
        Rag.TopK = 1;
        var doc = await IndexAsync(Kb.Id, "Policy", "vacation days policy staff");
        var validVersion = doc.Versions.Single().Id;
        var stale = Doc(doc.Id).AddVersion("policy-2.pdf", DetectedFileType.Pdf, "key/v2", H.Clock.UtcNow);
        await H.Db.SaveChangesAsync(CancellationToken.None);
        for (var i = 0; i < 3; i++)
        {
            await PutPointAsync(Doc(doc.Id), stale.Id, Question, chunkIndex: i); // exact match: ranks above the valid chunk
        }

        var chunks = await Retrieval().RetrieveAsync(Kb.Id, Question, CancellationToken.None);

        var chunk = Assert.Single(chunks);
        Assert.Equal(validVersion, chunk.VersionId);
        Assert.True(Vectors.Searches.Single().Limit >= 4); // TopK 1 x multiplier 4: the window is wider than TopK
    }

    [Fact]
    public async Task Retrieve_CandidateWindow_IsTopKTimesMultiplier_CappedByMaxCandidates_AndNeverBelowTopK()
    {
        await IndexAsync(Kb.Id, "A", "vacation days policy");

        Rag.TopK = 3; Rag.OverfetchMultiplier = 4; Rag.MaxCandidates = 50;
        await Retrieval().RetrieveAsync(Kb.Id, Question, CancellationToken.None);
        Rag.MaxCandidates = 5;
        await Retrieval().RetrieveAsync(Kb.Id, Question, CancellationToken.None);
        Rag.MaxCandidates = 1; // misconfigured below TopK
        await Retrieval().RetrieveAsync(Kb.Id, Question, CancellationToken.None);

        Assert.Equal([12, 5, 3], Vectors.Searches.Select(s => s.Limit));
    }

    [Fact]
    public async Task Retrieve_TrimsToTopK_AfterValidation()
    {
        Rag.TopK = 2;
        for (var i = 0; i < 4; i++)
        {
            await IndexAsync(Kb.Id, "Doc" + i, $"vacation days policy staff number{i}");
        }

        var chunks = await Retrieval().RetrieveAsync(Kb.Id, Question, CancellationToken.None);

        Assert.Equal(2, chunks.Count);
        Assert.True(chunks[0].Score >= chunks[1].Score);
    }

    [Fact]
    public async Task Retrieve_DropsHitWhoseKnowledgeBaseDiffersFromTheFilter()
    {
        var other = H.AddKnowledgeBase("Other", Owner.Id);
        await IndexAsync(Kb.Id, "Unrelated mine", "quarterly parking garage maintenance schedule"); // this knowledge base has something indexed
        var theirs = await IndexAsync(other.Id, "Theirs", "vacation days policy confidential other kb");
        Vectors.Rewrite = hits => hits.Concat(Store.Snapshot(Indexes().GetActiveAsync(CancellationToken.None).GetAwaiter().GetResult().Collection)
            .Where(p => p.Payload.DocumentId == theirs.Id).Select(p => new VectorHit(p.Id, 0.99f, p.Payload))).ToList(); // a broken filter returns it anyway

        var chunks = await Retrieval().RetrieveAsync(Kb.Id, Question, CancellationToken.None);

        Assert.Empty(chunks);
    }

    [Fact]
    public async Task Retrieve_DropsHitWhosePayloadKnowledgeBaseDiffersFromTheFilter_EvenWhenSqlPutsTheDocumentInTheFilteredKnowledgeBase()
    {
        var other = H.AddKnowledgeBase("Other", Owner.Id);
        var mine = await IndexAsync(Kb.Id, "Mine", "vacation days policy for staff");
        var index = await Indexes().GetActiveAsync(CancellationToken.None);
        Vectors.Rewrite = _ => Store.Snapshot(index.Collection).Where(p => p.Payload.DocumentId == mine.Id)
            .Select(p => new VectorHit(p.Id, 0.99f, p.Payload with { KnowledgeBaseId = other.Id })).ToList(); // the payload disagrees with the filter

        Assert.Empty(await Retrieval().RetrieveAsync(Kb.Id, Question, CancellationToken.None));
    }

    [Fact]
    public async Task Retrieve_DropsHitWhosePayloadClaimsThisKnowledgeBaseButSqlSaysAnother()
    {
        var other = H.AddKnowledgeBase("Other", Owner.Id);
        await IndexAsync(Kb.Id, "Unrelated mine", "quarterly parking garage maintenance schedule");
        var theirs = await IndexAsync(other.Id, "Theirs", "vacation days policy confidential other kb");
        var index = await Indexes().GetActiveAsync(CancellationToken.None);
        Vectors.Rewrite = _ => Store.Snapshot(index.Collection).Where(p => p.Payload.DocumentId == theirs.Id)
            .Select(p => new VectorHit(p.Id, 0.99f, p.Payload with { KnowledgeBaseId = Kb.Id })).ToList(); // corrupt payload

        var chunks = await Retrieval().RetrieveAsync(Kb.Id, Question, CancellationToken.None);

        Assert.Empty(chunks);
    }

    [Fact]
    public async Task Retrieve_DropsHitWhoseVersionIsNotIndexedInSql()
    {
        var doc = await IndexAsync(Kb.Id, "Broken", "vacation days policy for staff");
        Doc(doc.Id).FailIndexedVersion(doc.Versions.Single().Id, "extraction_failed"); // flagged by a rebuild; vectors may linger
        await H.Db.SaveChangesAsync(CancellationToken.None);

        var chunks = await Retrieval().RetrieveAsync(Kb.Id, Question, CancellationToken.None);

        Assert.Empty(chunks);
    }

    [Fact]
    public async Task Retrieve_NonMember_GetsNothing_AndNothingIsEmbeddedOrSearched()
    {
        await IndexAsync(Kb.Id, "A", "vacation days policy for staff");
        var stranger = H.AddUser("stranger@example.com");
        H.SignInAs(stranger);
        Embeddings.Purposes.Clear();
        Vectors.Searches.Clear();

        var chunks = await Retrieval().RetrieveAsync(Kb.Id, Question, CancellationToken.None);

        Assert.Empty(chunks);
        Assert.Empty(Embeddings.Purposes);
        Assert.Empty(Vectors.Searches);
    }

    [Fact]
    public async Task Retrieve_AdminWhoIsNotAMember_GetsNothing()
    {
        await IndexAsync(Kb.Id, "A", "vacation days policy for staff");
        var admin = H.AddUser("admin@example.com", role: EnterpriseRag.Domain.Identity.GlobalRole.Admin);
        H.SignInAs(admin);

        Assert.Empty(await Retrieval().RetrieveAsync(Kb.Id, Question, CancellationToken.None));
        Assert.DoesNotContain(Vectors.Searches, s => s.Filter.KnowledgeBaseIds.Contains(Kb.Id));
    }

    [Fact]
    public async Task Retrieve_SoftDeletedKnowledgeBase_GetsNothing()
    {
        await IndexAsync(Kb.Id, "A", "vacation days policy for staff");
        Kb.MarkDeleted(H.Clock.UtcNow);

        Assert.Empty(await Retrieval().RetrieveAsync(Kb.Id, Question, CancellationToken.None));
    }

    [Fact]
    public async Task Retrieve_RemovedMember_GetsNothingOnTheNextCall()
    {
        await IndexAsync(Kb.Id, "A", "vacation days policy for staff");
        var member = AddMember(Kb, "viewer@example.com", KnowledgeBaseRole.Viewer);
        H.SignInAs(member);
        Assert.NotEmpty(await Retrieval().RetrieveAsync(Kb.Id, Question, CancellationToken.None));

        Kb.RemoveMember(member.Id);

        Assert.Empty(await Retrieval().RetrieveAsync(Kb.Id, Question, CancellationToken.None));
    }

    [Fact]
    public async Task Retrieve_ScoreThreshold_ExcludesUnrelatedChunks()
    {
        await IndexAsync(Kb.Id, "Unrelated", "quarterly parking garage maintenance schedule");

        Assert.Empty(await Retrieval().RetrieveAsync(Kb.Id, Question, CancellationToken.None));
        Assert.Equal(Rag.ScoreThreshold, Vectors.Searches.Single().Threshold);
    }

    [Fact]
    public async Task Retrieve_IndexMismatch_Throws_AndSearchesNothing()
    {
        await IndexAsync(Kb.Id, "A", "vacation days policy for staff");
        Ollama.EmbeddingModel = "another-model"; // the owner changed the model: a rebuild is pending
        Vectors.Searches.Clear();

        await Assert.ThrowsAsync<IndexMismatchException>(() => Retrieval().RetrieveAsync(Kb.Id, Question, CancellationToken.None));

        Assert.Empty(Vectors.Searches);
    }

    [Fact]
    public async Task Retrieve_KnowledgeBaseWithNothingIndexed_ReturnsEmpty_WithoutNeedingAnIndexOrEmbedding()
    {
        H.AddDocument(Kb.Id, "Still uploading", DocumentVersionStatus.Uploaded); // no IndexedVersionId

        Assert.Empty(await Retrieval().RetrieveAsync(Kb.Id, Question, CancellationToken.None));

        Assert.Equal(0, Embeddings.CallCount);
        Assert.Empty(Vectors.Searches);
    }

    [Fact]
    public async Task Retrieve_VectorStoreDown_ThrowsDependencyUnavailable_WithoutTheQuestionInTheMessage()
    {
        await IndexAsync(Kb.Id, "A", "vacation days policy for staff");
        Store.FailWith = new EnterpriseRag.Application.Common.DependencyUnavailableException(EnterpriseRag.Application.Common.FailureReasonCodes.VectorStoreUnavailable);

        var ex = await Assert.ThrowsAsync<EnterpriseRag.Application.Common.DependencyUnavailableException>(
            () => Retrieval().RetrieveAsync(Kb.Id, "SECRETQUESTIONTEXT", CancellationToken.None));

        Assert.DoesNotContain("SECRETQUESTIONTEXT", ex.Message);
    }
}
