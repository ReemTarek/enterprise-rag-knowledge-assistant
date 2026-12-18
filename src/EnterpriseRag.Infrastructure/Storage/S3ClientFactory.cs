using Amazon;
using Amazon.Runtime;
using Amazon.S3;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Infrastructure.Storage;

/// <summary>Builds the S3 client from <see cref="S3StorageOptions"/>. No credentials are ever read from configuration.</summary>
public static class S3ClientFactory
{
    /// <summary>
    /// <paramref name="credentials"/> is for tests only; production passes null so the SDK's default chain applies
    /// (environment variables, shared profile, container/instance role).
    /// </summary>
    public static IAmazonS3 Create(S3StorageOptions options, AWSCredentials? credentials = null)
    {
        var config = new AmazonS3Config
        {
            ForcePathStyle = options.ForcePathStyle,
            // Defaults documented in docs/INFRASTRUCTURE.md: SDK retry (standard mode, 3 attempts); explicit timeouts so a
            // stalled endpoint cannot hold an upload or download forever.
            MaxErrorRetry = 3,
            Timeout = TimeSpan.FromMinutes(2),
            // S3-compatible endpoints do not all support the newer default integrity checksums.
            RequestChecksumCalculation = RequestChecksumCalculation.WHEN_REQUIRED,
            ResponseChecksumValidation = ResponseChecksumValidation.WHEN_REQUIRED,
        };

        if (!string.IsNullOrWhiteSpace(options.ServiceUrl))
        {
            config.ServiceURL = options.ServiceUrl;
            config.AuthenticationRegion = options.Region;
        }
        else
        {
            config.RegionEndpoint = RegionEndpoint.GetBySystemName(options.Region);
        }

        return credentials is null ? new AmazonS3Client(config) : new AmazonS3Client(credentials, config);
    }
}
