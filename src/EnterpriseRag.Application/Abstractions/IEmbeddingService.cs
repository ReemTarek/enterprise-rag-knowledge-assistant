namespace EnterpriseRag.Application.Abstractions;

/// <summary>Why a text is embedded: some models need different task prefixes for stored documents and for queries.</summary>
public enum EmbeddingPurpose
{
    Document,
    Query,
}

/// <summary>Turns texts into vectors. The provider (Ollama today) lives in Infrastructure.</summary>
public interface IEmbeddingService
{
    /// <summary>Configured embedding model name.</summary>
    string Model { get; }

    /// <summary>Configured vector size; every returned vector has exactly this many floats.</summary>
    int Dimensions { get; }

    /// <summary>One vector per input, in input order.</summary>
    /// <exception cref="Common.DependencyUnavailableException">The embedding service is unreachable, slow or failing.</exception>
    Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> inputs, EmbeddingPurpose purpose, CancellationToken ct);
}
