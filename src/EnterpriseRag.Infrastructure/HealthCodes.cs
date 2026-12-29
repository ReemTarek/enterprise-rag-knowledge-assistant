namespace EnterpriseRag.Infrastructure;

/// <summary>
/// Stable machine codes of the dependency health checks. A check puts exactly one of them in <c>HealthCheckResult.Data["code"]</c>;
/// <c>GET /api/admin/dependencies</c> returns that code (and the check name and status) and nothing else, so no host, URL, model name or
/// exception text can leak through a probe.
/// </summary>
public static class HealthCodes
{
    public const string Key = "code";
    public const string Ok = "ok";
    public const string OllamaUnreachable = "ollama_unreachable";
    public const string OllamaModelMissing = "ollama_model_missing";
    public const string VectorStoreUnavailable = "vector_store_unavailable";

    /// <summary>The only codes that may reach a response body.</summary>
    public static readonly IReadOnlyList<string> All = [Ok, OllamaUnreachable, OllamaModelMissing, VectorStoreUnavailable];
}
