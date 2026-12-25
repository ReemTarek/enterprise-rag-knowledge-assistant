using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Indexing;
using EnterpriseRag.Application.Security;
using EnterpriseRag.Application.Tests.Fakes;
using EnterpriseRag.Domain.Indexing;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Application.Tests.Indexing;

public sealed class IndexConfigurationServiceTests
{
    private readonly InMemoryAppDbContext _db = new();
    private readonly InMemoryQueryExecutor _query = new();
    private readonly InMemoryVectorStore _vectors = new();
    private readonly FakeClock _clock = new(new DateTime(2026, 12, 20, 9, 0, 0, DateTimeKind.Utc));
    private readonly FakeAuditLogger _audit = new();
    private readonly OllamaOptions _ollama = new() { EmbeddingModel = "bge-m3", EmbeddingDimensions = 1024 };
    private readonly RagOptions _rag = new() { ChunkSize = 700, ChunkOverlap = 100 };

    private IndexConfigurationService Service() => new(_db, _query, _vectors, _ollama, _rag, _clock, _audit);

    private List<IndexConfiguration> All() => _db.IndexConfigurations.ToList();

    [Fact]
    public async Task EnsureActive_CreatesActiveConfigAndCollection_FromLiveOptions()
    {
        var active = await Service().EnsureActiveAsync(CancellationToken.None);

        var config = Assert.Single(All());
        Assert.Equal(IndexConfigurationStatus.Active, config.Status);
        Assert.Equal(("bge-m3", 1024, 700, 100), (config.EmbeddingModel, config.Dimensions, config.ChunkSize, config.ChunkOverlap));
        Assert.Equal(new ActiveIndex(config.Id, config.CollectionName, "bge-m3", 1024), active);
        var info = await _vectors.GetCollectionAsync(config.CollectionName, CancellationToken.None);
        Assert.Equal(1024, info!.Dimensions);
    }

    [Fact]
    public async Task EnsureActive_Twice_DoesNotCreateSecondConfig()
    {
        var first = await Service().EnsureActiveAsync(CancellationToken.None);
        var second = await Service().EnsureActiveAsync(CancellationToken.None);

        Assert.Single(All());
        Assert.Equal(first, second);
    }

    [Fact]
    public async Task EnsureActive_RecreatesTheCollection_WhenTheVectorVolumeWasReset()
    {
        var active = await Service().EnsureActiveAsync(CancellationToken.None);
        await _vectors.DeleteCollectionAsync(active.Collection, CancellationToken.None);

        await Service().EnsureActiveAsync(CancellationToken.None);

        Assert.NotNull(await _vectors.GetCollectionAsync(active.Collection, CancellationToken.None));
        Assert.Single(All());
    }

    [Fact]
    public async Task EnsureActive_WhenLiveModelDiffers_ThrowsIndexMismatch_AndDoesNotSwitchSilently()
    {
        await Service().EnsureActiveAsync(CancellationToken.None);
        _ollama.EmbeddingModel = "nomic-embed-text";
        _ollama.EmbeddingDimensions = 768;

        await Assert.ThrowsAsync<IndexMismatchException>(() => Service().EnsureActiveAsync(CancellationToken.None));

        Assert.Single(All());
    }

    [Fact]
    public async Task GetActive_ReturnsTheActiveIndex_WithoutTouchingTheVectorStore()
    {
        var created = await Service().EnsureActiveAsync(CancellationToken.None);
        _vectors.FailWith = new InvalidOperationException("must not be called");

        Assert.Equal(created, await Service().GetActiveAsync(CancellationToken.None));
    }

    [Fact]
    public async Task GetActive_WhenNoActiveExists_ThrowsIndexMismatch()
    {
        var ex = await Assert.ThrowsAsync<IndexMismatchException>(() => Service().GetActiveAsync(CancellationToken.None));

        Assert.Equal(IndexMismatchException.NoActiveIndex, ex.Reason);
    }

    [Fact]
    public async Task GetActive_WhenLiveModelDiffers_ThrowsIndexMismatch()
    {
        await Service().EnsureActiveAsync(CancellationToken.None);
        _ollama.EmbeddingModel = "other-model";

        var ex = await Assert.ThrowsAsync<IndexMismatchException>(() => Service().GetActiveAsync(CancellationToken.None));

        Assert.Equal(IndexMismatchException.EmbeddingModelChanged, ex.Reason);
        Assert.DoesNotContain("other-model", ex.Message);
    }

    [Fact]
    public async Task GetActive_WhenLiveDimensionsDiffer_ThrowsIndexMismatch()
    {
        await Service().EnsureActiveAsync(CancellationToken.None);
        _ollama.EmbeddingDimensions = 768;

        var ex = await Assert.ThrowsAsync<IndexMismatchException>(() => Service().GetActiveAsync(CancellationToken.None));

        Assert.Equal(IndexMismatchException.EmbeddingDimensionsChanged, ex.Reason);
    }

    [Fact]
    public async Task Rebuild_CreatesBuildingWithDifferentCollection_ThanActive()
    {
        var active = await Service().EnsureActiveAsync(CancellationToken.None);

        var building = await Service().BeginRebuildAsync(CancellationToken.None);

        Assert.Equal(IndexConfigurationStatus.Building, building.Status);
        Assert.NotEqual(active.Collection, building.CollectionName);
        Assert.Equal(2, All().Count);
        Assert.NotNull(await _vectors.GetCollectionAsync(building.CollectionName, CancellationToken.None));
        Assert.Equal(active, await Service().GetActiveAsync(CancellationToken.None)); // queries keep using the old index
    }

    [Fact]
    public async Task Rebuild_UsesTheLiveModelAndDimensions_SoAModelChangeIsBuiltNextToTheOldIndex()
    {
        var active = await Service().EnsureActiveAsync(CancellationToken.None);
        _ollama.EmbeddingModel = "nomic-embed-text";
        _ollama.EmbeddingDimensions = 768;

        var building = await Service().BeginRebuildAsync(CancellationToken.None);

        Assert.Equal(("nomic-embed-text", 768), (building.EmbeddingModel, building.Dimensions));
        Assert.Equal(1024, (await _vectors.GetCollectionAsync(active.Collection, CancellationToken.None))!.Dimensions);
        Assert.Equal(768, (await _vectors.GetCollectionAsync(building.CollectionName, CancellationToken.None))!.Dimensions);
    }

    [Fact]
    public async Task Rebuild_WhileAnotherIsBuilding_IsAConflict()
    {
        await Service().EnsureActiveAsync(CancellationToken.None);
        await Service().BeginRebuildAsync(CancellationToken.None);

        await Assert.ThrowsAsync<ConflictException>(() => Service().BeginRebuildAsync(CancellationToken.None));

        Assert.Equal(2, All().Count);
    }

    [Fact]
    public async Task Activate_SwitchesAtomically_OldBecomesRetired()
    {
        var active = await Service().EnsureActiveAsync(CancellationToken.None);
        _ollama.EmbeddingModel = "nomic-embed-text";
        _ollama.EmbeddingDimensions = 768;
        var building = await Service().BeginRebuildAsync(CancellationToken.None);
        var savesBefore = _db.SaveCount;

        await Service().ActivateAsync(building.Id, CancellationToken.None);

        Assert.Equal(savesBefore + 1, _db.SaveCount); // one save: there is never a moment with two (or zero) Active
        var configs = All().ToDictionary(c => c.Id);
        Assert.Equal(IndexConfigurationStatus.Retired, configs[active.Id].Status);
        Assert.Equal(IndexConfigurationStatus.Active, configs[building.Id].Status);
        Assert.Equal(_clock.UtcNow, configs[building.Id].ActivatedAt);
        Assert.Equal("nomic-embed-text", (await Service().GetActiveAsync(CancellationToken.None)).EmbeddingModel);
        Assert.NotNull(await _vectors.GetCollectionAsync(active.Collection, CancellationToken.None)); // collection removal is RetireAsync's job
    }

    [Fact]
    public async Task Activate_RejectsAnUnknownOrNonBuildingConfiguration()
    {
        var active = await Service().EnsureActiveAsync(CancellationToken.None);

        await Assert.ThrowsAsync<NotFoundException>(() => Service().ActivateAsync(Guid.NewGuid(), CancellationToken.None));
        await Assert.ThrowsAsync<ConflictException>(() => Service().ActivateAsync(active.Id, CancellationToken.None));
    }

    [Fact]
    public async Task Retire_DeletesCollection()
    {
        var active = await Service().EnsureActiveAsync(CancellationToken.None);
        _ollama.EmbeddingModel = "nomic-embed-text";
        _ollama.EmbeddingDimensions = 768;
        var building = await Service().BeginRebuildAsync(CancellationToken.None);
        await Service().ActivateAsync(building.Id, CancellationToken.None);

        await Service().RetireAsync(active.Id, CancellationToken.None); // already Retired by Activate: this removes its collection

        Assert.Null(await _vectors.GetCollectionAsync(active.Collection, CancellationToken.None));
        Assert.Equal(IndexConfigurationStatus.Retired, All().Single(c => c.Id == active.Id).Status);
        Assert.NotNull(await _vectors.GetCollectionAsync(building.CollectionName, CancellationToken.None));
    }

    [Fact]
    public async Task Retire_AbandonsABuildingConfiguration_AndDeletesItsCollection()
    {
        await Service().EnsureActiveAsync(CancellationToken.None);
        var building = await Service().BeginRebuildAsync(CancellationToken.None);

        await Service().RetireAsync(building.Id, CancellationToken.None);

        Assert.Equal(IndexConfigurationStatus.Retired, All().Single(c => c.Id == building.Id).Status);
        Assert.Null(await _vectors.GetCollectionAsync(building.CollectionName, CancellationToken.None));
    }

    [Fact]
    public async Task Retire_UnknownConfiguration_IsNotFound() =>
        await Assert.ThrowsAsync<NotFoundException>(() => Service().RetireAsync(Guid.NewGuid(), CancellationToken.None));

    [Fact]
    public async Task Lifecycle_AuditsWithoutText()
    {
        var active = await Service().EnsureActiveAsync(CancellationToken.None);
        var building = await Service().BeginRebuildAsync(CancellationToken.None);
        await Service().ActivateAsync(building.Id, CancellationToken.None);
        await Service().RetireAsync(active.Id, CancellationToken.None);

        Assert.Equal(
            ["index.created", "index.rebuild_started", "index.activated", "index.retired"],
            _audit.Entries.Select(e => e.Action));
        Assert.All(_audit.Entries, e => Assert.Equal("IndexConfiguration", e.TargetType));
        Assert.All(_audit.Entries, e => Assert.DoesNotContain("text", e.DetailsJson ?? string.Empty, StringComparison.OrdinalIgnoreCase));
        Assert.Contains("bge-m3", _audit.Entries[0].DetailsJson);
    }

    [Fact]
    public async Task VectorStoreOutage_PropagatesAsDependencyUnavailable_AndSqlStateStaysRepairable()
    {
        _vectors.FailWith = new DependencyUnavailableException(FailureReasonCodes.VectorStoreUnavailable);

        await Assert.ThrowsAsync<DependencyUnavailableException>(() => Service().EnsureActiveAsync(CancellationToken.None));

        _vectors.FailWith = null;
        var active = await Service().EnsureActiveAsync(CancellationToken.None); // the retry finds the saved row and creates the collection
        Assert.Single(All());
        Assert.NotNull(await _vectors.GetCollectionAsync(active.Collection, CancellationToken.None));
    }
}
