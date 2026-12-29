using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseRag.API.IntegrationTests;

/// <summary>
/// The API host must build with the strictest container settings (scope validation and validate-on-build, which the framework
/// turns on in Development): a handler whose dependencies this host does not register must fail HERE, not when a developer
/// first starts the process. Worker-only handlers (indexing, rebuild, reconcile, purge) are registered in the Worker host only.
/// </summary>
public sealed class HostStartupValidationTests
{
    [Fact]
    public async Task ApiHost_InDevelopment_BuildsWithScopeAndBuildValidation()
    {
        await using var factory = new ApiFactory(environment: "Development");

        var exception = Record.Exception(() => factory.CreateClient());

        Assert.Null(exception);
    }

    [Fact]
    public async Task ApiHost_InProduction_BuildsWithExplicitScopeAndBuildValidation()
    {
        await using var factory = new ApiFactory();
        await using var strict = factory.WithWebHostBuilder(builder =>
            builder.UseDefaultServiceProvider(options =>
            {
                options.ValidateScopes = true;
                options.ValidateOnBuild = true;
            }));

        var exception = Record.Exception(() => strict.CreateClient());

        Assert.Null(exception);
    }
}
