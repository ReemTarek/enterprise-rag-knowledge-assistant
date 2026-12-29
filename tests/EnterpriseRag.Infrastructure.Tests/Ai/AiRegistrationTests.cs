using EnterpriseRag.Infrastructure.Ai;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Infrastructure.Tests.Ai;

public sealed class AiRegistrationTests
{
    [Fact]
    public void NumCtxAbove6144_LogsEvictionWarning_WithoutFailing()
    {
        var logger = new CapturingLogger<OllamaOptions>();

        AiRegistration.WarnAboutRiskyConfiguration(OllamaTest.Options(o => o.NumCtx = 8192), logger);

        var message = Assert.Single(logger.Messages);
        Assert.Contains("8192", message);
        Assert.Contains("evict", message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(4096)]
    [InlineData(6144)]
    public void NumCtxAtOrBelow6144_LogsNothing(int numCtx)
    {
        var logger = new CapturingLogger<OllamaOptions>();

        AiRegistration.WarnAboutRiskyConfiguration(OllamaTest.Options(o => o.NumCtx = numCtx), logger);

        Assert.Empty(logger.Messages);
    }
}
