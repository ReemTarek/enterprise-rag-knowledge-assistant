using System.ComponentModel.DataAnnotations;
using System.Net;

namespace EnterpriseRag.Shared.Options;

/// <summary>
/// Trusted reverse-proxy settings (<c>ForwardedHeaders</c> section). Disabled by default: without a proxy in front, the
/// client could spoof <c>X-Forwarded-For</c> and dodge the per-IP rate limits. When enabled, only requests whose
/// immediate peer is in <see cref="KnownProxies"/> or <see cref="KnownNetworks"/> have their forwarded headers honored.
/// </summary>
public sealed class ForwardedHeadersSettings : IValidatableObject
{
    public const string SectionName = "ForwardedHeaders";

    public bool Enabled { get; set; }

    /// <summary>CIDR ranges of trusted proxies, e.g. <c>172.16.0.0/12</c>.</summary>
    public string[] KnownNetworks { get; set; } = [];

    /// <summary>Individual trusted proxy IP addresses.</summary>
    public string[] KnownProxies { get; set; } = [];

    /// <summary>How many proxies to unwrap from the right of X-Forwarded-For (one nginx = 1).</summary>
    [Range(1, 10)]
    public int ForwardLimit { get; set; } = 1;

    public IEnumerable<ValidationResult> Validate(ValidationContext validationContext)
    {
        if (!Enabled)
        {
            yield break;
        }

        if ((KnownNetworks ?? []).Length == 0 && (KnownProxies ?? []).Length == 0)
        {
            yield return new ValidationResult(
                "ForwardedHeaders:Enabled requires at least one entry in KnownNetworks or KnownProxies.",
                [nameof(KnownNetworks), nameof(KnownProxies)]);
        }

        foreach (var network in KnownNetworks ?? [])
        {
            if (!IPNetwork.TryParse(network, out _))
            {
                yield return new ValidationResult(
                    $"ForwardedHeaders:KnownNetworks entry '{network}' is not a valid CIDR range.", [nameof(KnownNetworks)]);
            }
        }

        foreach (var proxy in KnownProxies ?? [])
        {
            if (!IPAddress.TryParse(proxy, out _))
            {
                yield return new ValidationResult(
                    $"ForwardedHeaders:KnownProxies entry '{proxy}' is not a valid IP address.", [nameof(KnownProxies)]);
            }
        }
    }
}
