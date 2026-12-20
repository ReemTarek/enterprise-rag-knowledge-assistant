using System.ComponentModel.DataAnnotations;

namespace EnterpriseRag.Shared.Options;

/// <summary>Document file storage, bound from the <c>Storage</c> configuration section and validated at startup.</summary>
public sealed class StorageOptions : IValidatableObject
{
    public const string SectionName = "Storage";
    public const string LocalProvider = "Local";
    public const string S3Provider = "S3";

    /// <summary>1 GiB: hard upper bound for <see cref="MaxFileSizeBytes"/>.</summary>
    public const long MaxAllowedFileSizeBytes = 1L << 30;

    /// <summary><c>Local</c> or <c>S3</c> (case-insensitive).</summary>
    public string Provider { get; set; } = LocalProvider;

    /// <summary>Upload size cap (default 25 MiB), enforced while streaming.</summary>
    [Range(1L, MaxAllowedFileSizeBytes)]
    public long MaxFileSizeBytes { get; set; } = 26_214_400;

    public LocalStorageOptions Local { get; set; } = new();

    public S3StorageOptions S3 { get; set; } = new();

    /// <summary>How long a soft-deleted document (or an abandoned upload) is kept before the purge removes it.</summary>
    [Range(1, 7 * 24 * 60)]
    public int PurgeGraceMinutes { get; set; } = 60;

    [Range(1, 24 * 60)]
    public int PurgeIntervalMinutes { get; set; } = 10;

    /// <summary>Leftover spool files (<c>rag-*.tmp</c>, Local <c>*.tmp</c>) older than this are swept by the Worker (minimum 5 so an upload in flight is never swept).</summary>
    [Range(5, 7 * 24 * 60)]
    public int TempSweepAgeMinutes { get; set; } = 60;

    public bool IsLocal => string.Equals(Provider, LocalProvider, StringComparison.OrdinalIgnoreCase);

    public bool IsS3 => string.Equals(Provider, S3Provider, StringComparison.OrdinalIgnoreCase);

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!IsLocal && !IsS3)
        {
            yield return new ValidationResult("Provider must be 'Local' or 'S3'.", [nameof(Provider)]);
        }

        if (IsLocal && string.IsNullOrWhiteSpace(Local?.RootPath))
        {
            yield return new ValidationResult("Local:RootPath is required when Provider is 'Local'.", [nameof(Local)]);
        }

        if (IsS3)
        {
            if (string.IsNullOrWhiteSpace(S3?.BucketName))
            {
                yield return new ValidationResult("S3:BucketName is required when Provider is 'S3'.", [nameof(S3)]);
            }

            if (string.IsNullOrWhiteSpace(S3?.Region))
            {
                yield return new ValidationResult("S3:Region is required when Provider is 'S3'.", [nameof(S3)]);
            }

            if (S3?.ServiceUrl is { Length: > 0 } url
                && (!Uri.TryCreate(url, UriKind.Absolute, out var uri)
                    || (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps)))
            {
                yield return new ValidationResult("S3:ServiceUrl must be an absolute http or https URL.", [nameof(S3)]);
            }
        }
    }
}

public sealed class LocalStorageOptions
{
    /// <summary>Directory holding the objects; must be outside the web root and the repository. No default.</summary>
    public string RootPath { get; set; } = string.Empty;
}

public sealed class S3StorageOptions
{
    public string BucketName { get; set; } = string.Empty;

    public string Region { get; set; } = string.Empty;

    /// <summary>Custom endpoint (e.g. LocalStack); null for AWS.</summary>
    public string? ServiceUrl { get; set; }

    public bool ForcePathStyle { get; set; }
}
