using EnterpriseRag.Shared.Options;
using Microsoft.Extensions.Options;

namespace EnterpriseRag.Application.Tests.Options;

public sealed class IngestionTimingValidatorTests
{
    private static ValidateOptionsResult Validate(int claimMinutes, int extractionSeconds, int ollamaSeconds)
    {
        var ai = new AiOptions { Ollama = { TimeoutSeconds = ollamaSeconds } };
        return new IngestionTimingValidator(Microsoft.Extensions.Options.Options.Create(ai))
            .Validate(null, new IngestionOptions { ClaimTimeoutMinutes = claimMinutes, ExtractionTimeoutSeconds = extractionSeconds });
    }

    [Fact]
    public void Defaults_AreValid() => Assert.True(Validate(15, 120, 180).Succeeded); // 900 s > 120 + 3 x 180 = 660 s

    [Theory]
    [InlineData(11, 120, 180)] // 660 s is not MORE than 660 s
    [InlineData(5, 120, 180)]
    [InlineData(15, 400, 180)] // 400 + 540 = 940 s
    [InlineData(15, 120, 300)] // 120 + 900 = 1020 s
    public void ClaimTimeoutNotAboveExtractionPlusEmbeddingBatch_IsRejected_WithAMessageNamingTheOptions(int claim, int extraction, int ollama)
    {
        var result = Validate(claim, extraction, ollama);

        Assert.True(result.Failed);
        Assert.Contains("Ingestion:ClaimTimeoutMinutes", result.FailureMessage);
        Assert.Contains("Ai:Ollama:TimeoutSeconds", result.FailureMessage);
    }

    [Fact]
    public void JustAboveTheMinimum_IsAccepted() => Assert.True(Validate(12, 120, 180).Succeeded); // 720 s > 660 s
}
