using System.ComponentModel.DataAnnotations;

namespace EnterpriseRag.Shared.Options;

/// <summary>Qdrant REST endpoint (section <c>Qdrant</c>; env <c>Qdrant__BaseUrl</c>, <c>Qdrant__ApiKey</c>).</summary>
public sealed class QdrantOptions : IValidatableObject
{
    public const string SectionName = "Qdrant";

    [Required(AllowEmptyStrings = false)]
    public string BaseUrl { get; set; } = "http://localhost:6333";

    /// <summary>Optional; sent as the <c>api-key</c> header. Never log it.</summary>
    public string? ApiKey { get; set; }

    /// <summary>Per-request timeout.</summary>
    [Range(1, 600)]
    public int TimeoutSeconds { get; set; } = 30;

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
