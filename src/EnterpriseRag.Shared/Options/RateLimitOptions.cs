using System.ComponentModel.DataAnnotations;

namespace EnterpriseRag.Shared.Options;

/// <summary>
/// Fixed-window rate limits (per client IP for login and refresh, per signed-in user for uploads and answers), bound from the
/// <c>RateLimit</c> configuration section. The defaults are the production values (SECURITY.md); only test environments (the E2E stack,
/// where every browser and worker shares one IP) raise them.
/// </summary>
public sealed class RateLimitOptions
{
    public const string SectionName = "RateLimit";

    /// <summary>Login and password change (shared bucket: both are current-password oracles).</summary>
    [Range(1, 100_000)]
    public int LoginPermitsPerMinute { get; set; } = 10;

    /// <summary>Refresh and logout.</summary>
    [Range(1, 100_000)]
    public int RefreshPermitsPerMinute { get; set; } = 30;

    /// <summary>Document uploads and replacements, per signed-in user (per client IP when anonymous).</summary>
    [Range(1, 100_000)]
    public int UploadPermitsPerMinute { get; set; } = 20;

    /// <summary>Questions to the answer endpoint, per signed-in user (every question costs an embedding and a chat call on one shared Ollama host).</summary>
    [Range(1, 100_000)]
    public int AnswerPermitsPerMinute { get; set; } = 10;

    /// <summary>
    /// Length of every fixed window in seconds (1 to 3600). It applies to ALL four policies (login, refresh, upload, answer), so the
    /// "per minute" in their names is only true at the default 60: a smaller window shrinks every limit's period (10 per 3 seconds is
    /// not 10 per minute), a larger one stretches it. Production keeps 60; tests change it so a count-based assertion cannot straddle a
    /// window boundary, or so a window can be seen to end quickly.
    /// </summary>
    [Range(1, 3600)]
    public int WindowSeconds { get; set; } = 60;
}
