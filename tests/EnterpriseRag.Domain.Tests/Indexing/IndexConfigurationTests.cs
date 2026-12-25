using System.Text.RegularExpressions;
using EnterpriseRag.Domain.Common;
using EnterpriseRag.Domain.Indexing;

namespace EnterpriseRag.Domain.Tests.Indexing;

public sealed class IndexConfigurationTests
{
    private static readonly DateTime Now = new(2026, 12, 20, 10, 0, 0, DateTimeKind.Utc);

    private static IndexConfiguration Create(IndexConfigurationStatus initial = IndexConfigurationStatus.Building, string model = "bge-m3", int dimensions = 1024) =>
        IndexConfiguration.Create(model, dimensions, 700, 100, initial, Now);

    [Fact]
    public void Create_BuildsSluggedCollectionName()
    {
        var config = Create();

        Assert.StartsWith("chunks-bge-m3-1024-", config.CollectionName);
        Assert.Matches("^[a-z0-9-]+$", config.CollectionName);
        Assert.Equal("bge-m3", config.EmbeddingModel);
        Assert.Equal(1024, config.Dimensions);
        Assert.Equal(700, config.ChunkSize);
        Assert.Equal(100, config.ChunkOverlap);
    }

    [Theory]
    [InlineData("Qwen3:8B/Instruct v2", "chunks-qwen3-8b-instruct-v2-768-")]
    [InlineData("nomic-embed-text:latest", "chunks-nomic-embed-text-latest-768-")]
    [InlineData("  --Ünïcode__Model--  ", "chunks-n-code-model-768-")]
    [InlineData("!!!", "chunks-model-768-")]
    public void Create_SlugsHostileModelNames(string model, string expectedPrefix)
    {
        var config = Create(model: model, dimensions: 768);

        Assert.StartsWith(expectedPrefix, config.CollectionName);
        Assert.Matches("^[a-z0-9-]+$", config.CollectionName);
        Assert.DoesNotContain("--", config.CollectionName);
    }

    [Fact]
    public void Create_KeepsTheCollectionNameWithinTheVectorStoreLimit_ForAVeryLongModelName()
    {
        var config = Create(model: new string('x', IndexConfiguration.MaxModelLength), dimensions: int.MaxValue);

        Assert.True(config.CollectionName.Length <= 64, config.CollectionName);
        Assert.Matches("^[a-z0-9-]{1,64}$", config.CollectionName);
    }

    [Fact]
    public void Create_GivesDistinctCollectionNames_ForTwoConfigurationsCreatedBackToBack()
    {
        // Version 7 ids share their leading hex digits when created in the same minute: the suffix must come from the random part.
        var names = Enumerable.Range(0, 50).Select(_ => Create().CollectionName).ToHashSet();

        Assert.Equal(50, names.Count);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Create_RejectsBlankModel(string model) =>
        Assert.Throws<DomainException>(() => Create(model: model));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void Create_RejectsNonPositiveDimensions(int dimensions) =>
        Assert.Throws<DomainException>(() => Create(dimensions: dimensions));

    [Theory]
    [InlineData(0, 0)]
    [InlineData(100, 100)]
    [InlineData(100, 200)]
    [InlineData(100, -1)]
    public void Create_RejectsInvalidChunkSettings(int size, int overlap) =>
        Assert.Throws<DomainException>(() => IndexConfiguration.Create("m", 4, size, overlap, IndexConfigurationStatus.Building, Now));

    [Fact]
    public void Create_RejectsRetiredAsInitialStatus() =>
        Assert.Throws<DomainException>(() => Create(IndexConfigurationStatus.Retired));

    [Fact]
    public void Create_ActiveStampsActivatedAt_BuildingDoesNot()
    {
        Assert.Equal(Now, Create(IndexConfigurationStatus.Active).ActivatedAt);
        Assert.Null(Create(IndexConfigurationStatus.Building).ActivatedAt);
    }

    [Fact]
    public void Transitions_FollowTable_AndRejectIllegalOnes()
    {
        var later = Now.AddHours(1);

        var building = Create();
        building.Activate(later);
        Assert.Equal(IndexConfigurationStatus.Active, building.Status);
        Assert.Equal(later, building.ActivatedAt);
        Assert.Throws<DomainException>(() => building.Activate(later)); // Active -> Active
        building.Retire();
        Assert.Equal(IndexConfigurationStatus.Retired, building.Status);
        Assert.Throws<DomainException>(() => building.Activate(later)); // Retired -> Active
        Assert.Throws<DomainException>(building.Retire); // Retired -> Retired

        var neverActive = Create();
        neverActive.Retire(); // Building -> Retired
        Assert.Equal(IndexConfigurationStatus.Retired, neverActive.Status);
        Assert.Null(neverActive.ActivatedAt);
    }

    [Theory]
    [InlineData(IndexConfigurationStatus.Building, IndexConfigurationStatus.Active, true)]
    [InlineData(IndexConfigurationStatus.Active, IndexConfigurationStatus.Retired, true)]
    [InlineData(IndexConfigurationStatus.Building, IndexConfigurationStatus.Retired, true)]
    [InlineData(IndexConfigurationStatus.Active, IndexConfigurationStatus.Building, false)]
    [InlineData(IndexConfigurationStatus.Retired, IndexConfigurationStatus.Active, false)]
    [InlineData(IndexConfigurationStatus.Retired, IndexConfigurationStatus.Building, false)]
    [InlineData(IndexConfigurationStatus.Active, IndexConfigurationStatus.Active, false)]
    public void CanTransition_MatchesTheTable(IndexConfigurationStatus from, IndexConfigurationStatus to, bool allowed) =>
        Assert.Equal(allowed, IndexConfiguration.CanTransition(from, to));
}
