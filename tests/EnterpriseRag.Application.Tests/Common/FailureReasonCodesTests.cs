using EnterpriseRag.Application.Common;

namespace EnterpriseRag.Application.Tests.Common;

public sealed class FailureReasonCodesTests
{
    [Theory]
    [InlineData("embedding_unavailable", true)]
    [InlineData("vector_store_unavailable", true)]
    [InlineData("timeout", true)]
    [InlineData("worker_lost", true)]
    [InlineData("index_mismatch", true)]
    [InlineData("no_text", false)]
    [InlineData("extraction_failed", false)]
    [InlineData("processing_error", false)]
    [InlineData("chat_unavailable", false)]
    [InlineData("anything_else", false)]
    public void IsTransient_MatchesTheSpecifiedSet(string code, bool expected)
    {
        Assert.Equal(expected, FailureReasonCodes.IsTransient(code));
    }

    [Fact]
    public void DependencyUnavailableException_CarriesCodeOnly()
    {
        var ex = new DependencyUnavailableException(FailureReasonCodes.EmbeddingUnavailable, new IOException("secret detail"));

        Assert.Equal("embedding_unavailable", ex.Code);
        Assert.Equal("A required service is unavailable: embedding_unavailable", ex.Message);
        Assert.NotNull(ex.InnerException);
    }
}
