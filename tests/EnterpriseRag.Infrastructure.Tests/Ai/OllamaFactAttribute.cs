using System.Text.Json;

namespace EnterpriseRag.Infrastructure.Tests.Ai;

/// <summary>
/// <c>[Fact]</c> that is skipped (with a visible reason) when Ollama is not reachable or a required model is not pulled,
/// so CI without Ollama stays green. xunit v2 has no dynamic skip, so the reason is decided at discovery time.
/// The URL comes from <c>Ai__Ollama__BaseUrl</c> (default <c>http://localhost:11434</c>).
/// </summary>
[AttributeUsage(AttributeTargets.Method)]
public sealed class OllamaFactAttribute : FactAttribute
{
    private static readonly Lazy<(string Url, HashSet<string>? Models)> Probe = new(ProbeOllama);

    public static string BaseUrl => Probe.Value.Url;

    public OllamaFactAttribute(params string[] models)
    {
        var (url, available) = Probe.Value;
        foreach (var model in models)
        {
            if (available is null || !available.Contains(Normalize(model)))
            {
                Skip = $"Category=Ollama: Ollama not reachable at {url} or model {model} not pulled — run 'ollama pull {model}'";
                return;
            }
        }
    }

    private static string Normalize(string name) => name.Contains(':') ? name : name + ":latest";

    private static (string Url, HashSet<string>? Models) ProbeOllama()
    {
        var url = Environment.GetEnvironmentVariable("Ai__Ollama__BaseUrl");
        url = string.IsNullOrWhiteSpace(url) ? "http://localhost:11434" : url.TrimEnd('/');
        try
        {
            using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(3) };
            using var json = JsonDocument.Parse(http.GetStringAsync(url + "/api/tags").GetAwaiter().GetResult());
            var names = json.RootElement.GetProperty("models").EnumerateArray()
                .Select(m => m.GetProperty("name").GetString() ?? string.Empty)
                .ToHashSet(StringComparer.Ordinal);
            return (url, names);
        }
        catch (Exception)
        {
            return (url, null);
        }
    }
}
