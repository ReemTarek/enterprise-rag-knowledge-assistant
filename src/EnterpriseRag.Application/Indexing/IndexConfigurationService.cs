using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Security;
using EnterpriseRag.Domain.Indexing;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Application.Indexing;

/// <summary>
/// Owns the lifecycle of <see cref="IndexConfiguration"/>s and their vector collections. SQL is the authority: the Active
/// row says which model and dimensions the index was built with, and the live options must agree with it before anything is
/// embedded, upserted or searched (<see cref="GetActiveAsync"/>). A different model is never mixed into an existing
/// collection: it is built as a second configuration (<see cref="BeginRebuildAsync"/>) and switched in with
/// <see cref="ActivateAsync"/>. Audit entries carry ids, model name, dimensions and collection name only.
/// </summary>
public sealed class IndexConfigurationService(
    IAppDbContext db,
    IAsyncQueryExecutor query,
    IVectorStore vectors,
    OllamaOptions ollama,
    RagOptions rag,
    IDateTimeProvider clock,
    IAuditLogger audit)
{
    /// <summary>
    /// The active index, created from the live options (and its collection created or recreated, for example after a Qdrant
    /// volume reset) when needed. Throws <see cref="IndexMismatchException"/> when an active index exists for another model
    /// or dimensions: changing the model needs an explicit rebuild, never a silent switch.
    /// </summary>
    public async Task<ActiveIndex> EnsureActiveAsync(CancellationToken ct)
    {
        var active = await FindActiveAsync(ct);
        if (active is null)
        {
            var created = IndexConfiguration.Create(
                ollama.EmbeddingModel, ollama.EmbeddingDimensions, rag.ChunkSize, rag.ChunkOverlap, IndexConfigurationStatus.Active, clock.UtcNow);
            db.Add(created);
            try
            {
                await db.SaveChangesAsync(ct);
                await audit.LogAsync("index.created", nameof(IndexConfiguration), created.Id.ToString(), Describe(created), ct);
                active = created;
            }
            catch (ConflictException)
            {
                // Another process created the Active configuration first: use theirs (the unique index allows only one).
                active = await FindActiveAsync(ct);
                if (active is null)
                {
                    throw;
                }
            }
        }

        var index = ToActiveIndex(active);
        EnsureMatchesLiveOptions(active);
        await vectors.EnsureCollectionAsync(index.Collection, index.Dimensions, ct);
        return index;
    }

    /// <summary>
    /// The active index when it matches the live options. Called on every ingest and every query; reads SQL only. Throws
    /// <see cref="IndexMismatchException"/> when there is no active index or the model or dimensions differ.
    /// </summary>
    public async Task<ActiveIndex> GetActiveAsync(CancellationToken ct)
    {
        var active = await FindActiveAsync(ct) ?? throw new IndexMismatchException(IndexMismatchException.NoActiveIndex);
        EnsureMatchesLiveOptions(active);
        return ToActiveIndex(active);
    }

    /// <summary>Creates a Building configuration from the live options with its own, new collection. Only one may build at a time.</summary>
    public async Task<IndexConfiguration> BeginRebuildAsync(CancellationToken ct)
    {
        if (await query.AnyAsync(db.IndexConfigurations.Where(c => c.Status == IndexConfigurationStatus.Building), ct))
        {
            throw new ConflictException("An index rebuild is already in progress.");
        }

        var building = IndexConfiguration.Create(
            ollama.EmbeddingModel, ollama.EmbeddingDimensions, rag.ChunkSize, rag.ChunkOverlap, IndexConfigurationStatus.Building, clock.UtcNow);
        db.Add(building);
        await db.SaveChangesAsync(ct);
        await vectors.EnsureCollectionAsync(building.CollectionName, building.Dimensions, ct);
        await audit.LogAsync("index.rebuild_started", nameof(IndexConfiguration), building.Id.ToString(), Describe(building), ct);
        return building;
    }

    /// <summary>Retires the current Active and activates the Building one in a single save: there is never a moment with two or none.</summary>
    public async Task ActivateAsync(Guid buildingId, CancellationToken ct)
    {
        var building = await query.FirstOrDefaultAsync(db.IndexConfigurations.Where(c => c.Id == buildingId), ct)
            ?? throw new NotFoundException(IndexNotFound);
        if (building.Status != IndexConfigurationStatus.Building)
        {
            throw new ConflictException("Only a Building index configuration can be activated.");
        }

        // Both rows change in ONE SaveChanges (one transaction). The filtered unique index (one Active) is checked per
        // statement and EF does not know about it, so the statement order is not something this code controls (the
        // Building row is in fact loaded first). Activate_OnRealSql_SwitchesTheActiveConfiguration_InOneSave pins that the
        // switch succeeds on real SQL; if a provider upgrade changed the order, that test fails.
        var previous = await FindActiveAsync(ct);
        previous?.Retire();
        building.Activate(clock.UtcNow);
        await db.SaveChangesAsync(ct);
        await audit.LogAsync("index.activated", nameof(IndexConfiguration), building.Id.ToString(), Describe(building), ct);
    }

    /// <summary>
    /// Retires a configuration (when it is not Retired yet) and deletes its vector collection. Idempotent: calling it for a
    /// configuration already retired by <see cref="ActivateAsync"/> only removes the collection (and a retry after a vector
    /// store outage finishes the job).
    /// </summary>
    public async Task RetireAsync(Guid id, CancellationToken ct)
    {
        var config = await query.FirstOrDefaultAsync(db.IndexConfigurations.Where(c => c.Id == id), ct)
            ?? throw new NotFoundException(IndexNotFound);
        if (config.Status != IndexConfigurationStatus.Retired)
        {
            config.Retire();
            await db.SaveChangesAsync(ct);
        }

        await vectors.DeleteCollectionAsync(config.CollectionName, ct);
        await audit.LogAsync("index.retired", nameof(IndexConfiguration), config.Id.ToString(), Describe(config), ct);
    }

    private const string IndexNotFound = "Index configuration not found.";

    private Task<IndexConfiguration?> FindActiveAsync(CancellationToken ct) =>
        query.FirstOrDefaultAsync(db.IndexConfigurations.Where(c => c.Status == IndexConfigurationStatus.Active), ct);

    private void EnsureMatchesLiveOptions(IndexConfiguration active)
    {
        if (!string.Equals(active.EmbeddingModel, ollama.EmbeddingModel, StringComparison.Ordinal))
        {
            throw new IndexMismatchException(IndexMismatchException.EmbeddingModelChanged);
        }

        if (active.Dimensions != ollama.EmbeddingDimensions)
        {
            throw new IndexMismatchException(IndexMismatchException.EmbeddingDimensionsChanged);
        }
    }

    private static ActiveIndex ToActiveIndex(IndexConfiguration c) => new(c.Id, c.CollectionName, c.EmbeddingModel, c.Dimensions);

    private static object Describe(IndexConfiguration c) => new
    {
        c.EmbeddingModel,
        c.Dimensions,
        c.CollectionName,
        c.ChunkSize,
        c.ChunkOverlap,
        Status = c.Status.ToString(),
    };
}
