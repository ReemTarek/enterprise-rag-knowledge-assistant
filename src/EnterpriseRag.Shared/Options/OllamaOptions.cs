using System.ComponentModel.DataAnnotations;

namespace EnterpriseRag.Shared.Options;

/// <remarks>
/// Model names and embedding dimensions are configuration only. Business logic must never
/// hardcode model or dimension values; read them from these options.
/// </remarks>
public sealed class OllamaOptions : IValidatableObject
{
    [Required(AllowEmptyStrings = false)]
    public string BaseUrl { get; set; } = "http://localhost:11434";

    [Required(AllowEmptyStrings = false)]
    public string ChatModel { get; set; } = "qwen3:8b";

    [Required(AllowEmptyStrings = false)]
    public string EmbeddingModel { get; set; } = "bge-m3";

    // No default on purpose: it depends on the embedding model and must be configured.
    // An unset value (0) fails validation.
    [Range(1, int.MaxValue)]
    public int EmbeddingDimensions { get; set; }

    [Range(1, int.MaxValue)]
    public int TimeoutSeconds { get; set; } = 180;

    /// <summary>Chats allowed in flight at once on the single Ollama host; the rest wait in a bounded queue.</summary>
    [Range(1, 16)]
    public int MaxConcurrentChats { get; set; } = 2;

    /// <summary>How long a chat call waits for a free slot before it fails with a "busy" error.</summary>
    [Range(1, 600)]
    public int QueueWaitSeconds { get; set; } = 60;

    /// <summary>Text put in front of query texts (<c>nomic-embed-text</c> needs <c>search_query: </c>; <c>bge-m3</c> none).</summary>
    public string QueryPrefix { get; set; } = string.Empty;

    /// <summary>Text put in front of document texts (<c>nomic-embed-text</c> needs <c>search_document: </c>; <c>bge-m3</c> none).</summary>
    public string DocumentPrefix { get; set; } = string.Empty;

    /// <summary>Largest <see cref="NumCtx"/> measured to keep the embedding and chat model resident together on an 8 GB GPU.</summary>
    public const int MaxNumCtxForEightGbGpu = 6144;

    /// <summary>
    /// Context window requested per chat call (<c>options.num_ctx</c>), sent identically on every chat call. Measured on an
    /// RTX 5050 (8 GB): 4096 and 6144 keep <c>bge-m3</c> and <c>qwen3:8b</c> resident together; 8192 makes them evict each
    /// other on every call (11-15 s). Larger values are allowed but logged as a warning when the options are first resolved (see ADR 0002).
    /// </summary>
    [Range(512, 131072)]
    public int NumCtx { get; set; } = MaxNumCtxForEightGbGpu;

    /// <summary>True when <see cref="NumCtx"/> exceeds the value measured to be safe on an 8 GB GPU (a warning, not an error).</summary>
    public bool NumCtxMayEvictModelsOnSmallGpu => NumCtx > MaxNumCtxForEightGbGpu;

    /// <summary>
    /// <c>keep_alive</c> sent in every embed and chat request body: how long Ollama keeps the model loaded after a call
    /// (a duration such as <c>30m</c> or <c>1h30m</c>, or a whole number of seconds: <c>-1</c> forever, <c>0</c> unload at once).
    /// Ollama rejects a bare number sent as a JSON string (HTTP 400, measured), so whole numbers are sent as JSON numbers
    /// and durations as JSON strings (see <see cref="KeepAliveRequestValue"/>).
    /// </summary>
    [Required(AllowEmptyStrings = false)]
    [RegularExpression(@"^(-?\d{1,9}|-?(\d+(\.\d+)?(ms|s|m|h))+)$", ErrorMessage = "KeepAlive must be a duration such as 30m or 1h30m, or a whole number of seconds.")]
    public string KeepAlive { get; set; } = "30m";

    /// <summary>The value to serialise as <c>keep_alive</c>: a number for a whole number of seconds, otherwise the duration string.</summary>
    public object KeepAliveRequestValue =>
        int.TryParse(KeepAlive, System.Globalization.NumberStyles.AllowLeadingSign, System.Globalization.CultureInfo.InvariantCulture, out var seconds)
            ? seconds
            : KeepAlive;

    /// <summary>
    /// Longest silence of the model between the lines of a streaming chat call (no line for this long ends the stream with a <c>timeout</c>).
    /// The timer starts when the response headers arrive: connecting and a cold model load are bounded by <see cref="TimeoutSeconds"/> only.
    /// The total length of the stream is bounded by <see cref="TimeoutSeconds"/>, so the reverse-proxy worst case does not change.
    /// </summary>
    [Range(1, 600)]
    public int ChatIdleTimeoutSeconds { get; set; } = 60;

    /// <summary>Per-attempt timeout of a query embedding (an interactive question), much shorter than <see cref="TimeoutSeconds"/>.</summary>
    [Range(1, 600)]
    public int QueryTimeoutSeconds { get; set; } = 30;

    /// <summary>Retries after the first failed query-embedding attempt (document embeddings keep 3 attempts).</summary>
    [Range(0, 3)]
    public int QueryMaxRetries { get; set; } = 1;

    /// <summary>Inputs per <c>/api/embed</c> call.</summary>
    [Range(1, 256)]
    public int EmbeddingBatchSize { get; set; } = 16;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!Uri.TryCreate(BaseUrl, UriKind.Absolute, out var uri)
            || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            yield return new ValidationResult(
                "BaseUrl must be an absolute http or https URL.", [nameof(BaseUrl)]);
        }
    }
}
