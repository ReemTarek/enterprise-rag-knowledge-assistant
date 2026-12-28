using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Tests.Fakes;
using EnterpriseRag.Infrastructure;
using EnterpriseRag.Infrastructure.VectorStore;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace EnterpriseRag.Infrastructure.Tests.VectorStore;

public sealed class VectorStoreHealthCheckTests
{
    [Fact]
    public async Task Healthy_WhenTheStoreAnswers_EvenThoughTheProbeCollectionDoesNotExist()
    {
        var result = await new VectorStoreHealthCheck(new InMemoryVectorStore()).CheckHealthAsync(new HealthCheckContext(), CancellationToken.None);

        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Equal("ok", result.Data[HealthCodes.Key]);
    }

    [Fact]
    public async Task Unhealthy_WithTheStableCode_AndNoInternals_WhenTheStoreIsDown()
    {
        var store = new InMemoryVectorStore { FailWith = new DependencyUnavailableException("vector_store_unavailable", new HttpRequestException("10.9.8.7:6333")) };

        var result = await new VectorStoreHealthCheck(store).CheckHealthAsync(new HealthCheckContext(), CancellationToken.None);

        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.Equal("vector_store_unavailable", result.Data[HealthCodes.Key]);
        Assert.DoesNotContain("10.9.8.7", result.Description);
        Assert.Null(result.Exception);
    }
}
