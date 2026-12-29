using Microsoft.Extensions.Options;

namespace EnterpriseRag.Shared.Options;

/// <summary>
/// The stale sweep treats a <c>Processing</c> version as abandoned after <see cref="IngestionOptions.ClaimTimeoutMinutes"/>
/// without a proof of life, and the run only proves life between steps. The longest step is text extraction
/// (<see cref="IngestionOptions.ExtractionTimeoutSeconds"/>) or one embedding batch (the Ollama timeout, tried up to
/// <see cref="EmbeddingAttempts"/> times). A claim timeout shorter than extraction plus one such batch would let the sweep hand a
/// healthy, slow job to a second worker; the Worker refuses to start with such a configuration.
/// </summary>
public sealed class IngestionTimingValidator(IOptions<AiOptions> ai) : IValidateOptions<IngestionOptions>
{
    /// <summary>Attempts the Ollama client makes for one document embedding request (<c>OllamaHttpClient.MaxAttempts</c>).</summary>
    public const int EmbeddingAttempts = 3;

    public static int MinimumClaimTimeoutSeconds(IngestionOptions ingestion, OllamaOptions ollama) =>
        ingestion.ExtractionTimeoutSeconds + (EmbeddingAttempts * ollama.TimeoutSeconds);

    public ValidateOptionsResult Validate(string? name, IngestionOptions options)
    {
        var minimum = MinimumClaimTimeoutSeconds(options, ai.Value.Ollama);
        return options.ClaimTimeoutMinutes * 60 > minimum
            ? ValidateOptionsResult.Success
            : ValidateOptionsResult.Fail(
                $"Ingestion:ClaimTimeoutMinutes ({options.ClaimTimeoutMinutes}) must exceed Ingestion:ExtractionTimeoutSeconds plus one embedding batch " +
                $"({EmbeddingAttempts} x Ai:Ollama:TimeoutSeconds), i.e. more than {minimum} seconds.");
    }
}
