using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Infrastructure.Ai;

/// <summary><see cref="IEmbeddingService"/> over Ollama <c>POST /api/embed</c>, batched; model, dimension and prefixes come from options.</summary>
public sealed class OllamaEmbeddingService(OllamaHttpClient client, OllamaOptions options) : IEmbeddingService
{
    public string Model => options.EmbeddingModel;

    public int Dimensions => options.EmbeddingDimensions;

    public async Task<IReadOnlyList<float[]>> EmbedAsync(IReadOnlyList<string> inputs, EmbeddingPurpose purpose, CancellationToken ct)
    {
        var prefix = purpose == EmbeddingPurpose.Query ? options.QueryPrefix : options.DocumentPrefix;
        var isQuery = purpose == EmbeddingPurpose.Query;
        // An interactive question fails fast (short timeout, at most QueryMaxRetries retries); ingestion keeps the patient settings.
        TimeSpan? timeout = isQuery ? TimeSpan.FromSeconds(options.QueryTimeoutSeconds) : null;
        var attempts = isQuery ? 1 + options.QueryMaxRetries : OllamaHttpClient.MaxAttempts;
        var vectors = new List<float[]>(inputs.Count);
        for (var offset = 0; offset < inputs.Count; offset += options.EmbeddingBatchSize)
        {
            var count = Math.Min(options.EmbeddingBatchSize, inputs.Count - offset);
            var batch = new string[count];
            for (var i = 0; i < count; i++)
            {
                batch[i] = prefix + inputs[offset + i];
            }

            var response = await client.PostAsync<OllamaEmbedRequest, OllamaEmbedResponse>(
                "api/embed",
                new OllamaEmbedRequest(options.EmbeddingModel, batch, options.KeepAliveRequestValue),
                FailureReasonCodes.EmbeddingUnavailable,
                retryTimeouts: true,
                ct,
                timeout,
                attempts);

            if (response.Embeddings is null || response.Embeddings.Length != count)
            {
                throw new InvalidOperationException("embedding_count_mismatch");
            }

            foreach (var vector in response.Embeddings)
            {
                if (vector is null || vector.Length != options.EmbeddingDimensions)
                {
                    throw new InvalidOperationException("embedding_dimension_mismatch");
                }

                vectors.Add(vector);
            }
        }

        return vectors;
    }
}
