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

    /// <summary>Context window requested per chat call (<c>options.num_ctx</c>).</summary>
    [Range(512, 131072)]
    public int NumCtx { get; set; } = 8192;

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
