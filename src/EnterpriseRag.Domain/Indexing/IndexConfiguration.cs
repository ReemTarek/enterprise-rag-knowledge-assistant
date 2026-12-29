using System.Text;
using EnterpriseRag.Domain.Common;

namespace EnterpriseRag.Domain.Indexing;

/// <summary>
/// One embedding model + dimensions + chunking recipe and the vector collection that holds its points. A collection never
/// holds two models or two dimensions, so changing the model is a new configuration (built next to the active one, then
/// activated), never an in-place change.
/// </summary>
public sealed class IndexConfiguration : AuditableEntity
{
    public const int MaxModelLength = 200;
    private const string CollectionPrefix = "chunks-";
    private const int MaxCollectionNameLength = 64;
    private const int SuffixLength = 8;

    private IndexConfiguration()
    {
    }

    public string EmbeddingModel { get; private set; } = string.Empty;

    public int Dimensions { get; private set; }

    public string CollectionName { get; private set; } = string.Empty;

    public int ChunkSize { get; private set; }

    public int ChunkOverlap { get; private set; }

    public IndexConfigurationStatus Status { get; private set; }

    public DateTime? ActivatedAt { get; private set; }

    public static bool CanTransition(IndexConfigurationStatus from, IndexConfigurationStatus to) => (from, to) switch
    {
        (IndexConfigurationStatus.Building, IndexConfigurationStatus.Active) => true,
        (IndexConfigurationStatus.Active, IndexConfigurationStatus.Retired) => true,
        (IndexConfigurationStatus.Building, IndexConfigurationStatus.Retired) => true,
        _ => false,
    };

    /// <param name="initial">Building (a rebuild) or Active (the first configuration); Retired is not a starting state.</param>
    public static IndexConfiguration Create(
        string embeddingModel, int dimensions, int chunkSize, int chunkOverlap, IndexConfigurationStatus initial, DateTime utcNow)
    {
        if (string.IsNullOrWhiteSpace(embeddingModel) || embeddingModel.Length > MaxModelLength)
        {
            throw new DomainException($"Embedding model must be 1-{MaxModelLength} characters.");
        }

        if (dimensions < 1)
        {
            throw new DomainException("Dimensions must be positive.");
        }

        if (chunkSize < 1 || chunkOverlap < 0 || chunkOverlap >= chunkSize)
        {
            throw new DomainException("Chunk size must be positive and the overlap non-negative and smaller than the size.");
        }

        if (initial is not (IndexConfigurationStatus.Building or IndexConfigurationStatus.Active))
        {
            throw new DomainException("An index configuration starts Building or Active.");
        }

        var config = new IndexConfiguration
        {
            EmbeddingModel = embeddingModel.Trim(),
            Dimensions = dimensions,
            ChunkSize = chunkSize,
            ChunkOverlap = chunkOverlap,
            Status = initial,
            ActivatedAt = initial == IndexConfigurationStatus.Active ? utcNow : null,
        };
        config.CollectionName = BuildCollectionName(config.EmbeddingModel, dimensions, config.Id);
        return config;
    }

    public void Activate(DateTime utcNow)
    {
        TransitionTo(IndexConfigurationStatus.Active);
        ActivatedAt = utcNow;
    }

    public void Retire() => TransitionTo(IndexConfigurationStatus.Retired);

    private void TransitionTo(IndexConfigurationStatus to)
    {
        if (!CanTransition(Status, to))
        {
            throw new DomainException($"Illegal index configuration transition from {Status} to {to}.");
        }

        Status = to;
    }

    /// <summary>
    /// <c>chunks-{slug(model)}-{dimensions}-{8 hex}</c>, lowercase <c>[a-z0-9-]</c>, at most 64 characters. The suffix is taken
    /// from the END of the id: a version 7 id starts with a millisecond timestamp, so its first eight hex digits are identical
    /// for everything created within about a minute, which would give two back-to-back configurations the same collection.
    /// </summary>
    private static string BuildCollectionName(string model, int dimensions, Guid id)
    {
        var suffix = id.ToString("N")[^SuffixLength..];
        var dims = dimensions.ToString(System.Globalization.CultureInfo.InvariantCulture);
        var slugBudget = MaxCollectionNameLength - CollectionPrefix.Length - 1 - dims.Length - 1 - SuffixLength;
        var slug = Slug(model);
        if (slug.Length > slugBudget)
        {
            slug = slug[..slugBudget].TrimEnd('-');
        }

        return $"{CollectionPrefix}{(slug.Length == 0 ? "model" : slug)}-{dims}-{suffix}";
    }

    private static string Slug(string value)
    {
        var builder = new StringBuilder(value.Length);
        foreach (var c in value.ToLowerInvariant())
        {
            if (c is >= 'a' and <= 'z' or >= '0' and <= '9')
            {
                builder.Append(c);
            }
            else if (builder.Length > 0 && builder[^1] != '-')
            {
                builder.Append('-');
            }
        }

        return builder.ToString().TrimEnd('-');
    }
}
