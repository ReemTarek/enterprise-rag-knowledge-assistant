using EnterpriseRag.Infrastructure.Ai;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Infrastructure.Tests.Ai;

public sealed class EmbeddingAttemptsPinTests
{
    /// <summary>Shared cannot reference Infrastructure, so the timing validator keeps its own copy of the retry count: this pins them together.</summary>
    [Fact]
    public void TimingValidatorEmbeddingAttempts_EqualsTheOllamaClientsMaxAttempts()
    {
        Assert.Equal(OllamaHttpClient.MaxAttempts, IngestionTimingValidator.EmbeddingAttempts);
    }
}
