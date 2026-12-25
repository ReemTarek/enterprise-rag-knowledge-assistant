namespace EnterpriseRag.Application.Indexing;

/// <summary>The index configuration queries and ingestion use: which collection, built with which model and dimensions.</summary>
public sealed record ActiveIndex(Guid Id, string Collection, string EmbeddingModel, int Dimensions);

/// <summary>
/// There is no active index, or the configured embedding model or dimensions differ from it. Callers must stop (ingestion
/// fails the version with the transient <c>index_mismatch</c> code, queries answer 503): vectors of one model are never
/// searched with vectors of another. <see cref="Reason"/> is a stable code; the message carries nothing else.
/// </summary>
public sealed class IndexMismatchException(string reason) : Exception("index_mismatch: " + reason)
{
    public const string NoActiveIndex = "no_active_index";
    public const string EmbeddingModelChanged = "embedding_model_changed";
    public const string EmbeddingDimensionsChanged = "embedding_dimensions_changed";

    public string Reason { get; } = reason;
}
