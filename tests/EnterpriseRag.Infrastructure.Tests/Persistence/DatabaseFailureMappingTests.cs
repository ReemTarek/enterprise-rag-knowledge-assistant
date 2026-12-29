using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Domain.Indexing;
using EnterpriseRag.Infrastructure.Persistence;
using EnterpriseRag.Infrastructure.Tests.Persistence;
using Microsoft.Extensions.DependencyInjection;

namespace EnterpriseRag.Infrastructure.Tests.Persistence;

/// <summary>A database outage or a failing statement must reach Application as a stable, retryable code, never as a provider exception.</summary>
[Collection(SqlServerCollection.Name)]
public sealed class DatabaseFailureMappingTests(SqlServerFixture fixture)
{
    private static readonly DateTime Now = new(2026, 12, 28, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task SaveChanges_WithAFailingStatement_ThrowsDependencyUnavailable_DatabaseUnavailable()
    {
        await using var sp = InfrastructureHarness.Build(fixture.NewDatabaseConnectionString(), new FakeDateTimeProvider(Now));
        await InfrastructureHarness.MigrateAsync(sp);
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
        // A chunk row whose version does not exist: the foreign key rejects it (a DbUpdateException that is not a conflict).
        db.Add(DocumentChunk.Create(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 0, 5, null, null, null, new string('a', 64)));

        var ex = await Assert.ThrowsAsync<DependencyUnavailableException>(() => db.SaveChangesAsync(CancellationToken.None));

        Assert.Equal(FailureReasonCodes.DatabaseUnavailable, ex.Code);
        Assert.DoesNotContain("FK_", ex.Message); // the message carries the code only
    }

    [Fact]
    public async Task Query_AgainstAnUnreachableServer_ThrowsDependencyUnavailable_DatabaseUnavailable()
    {
        const string unreachable = "Server=127.0.0.1,1;Database=nope;User Id=sa;Password=Nope-1234;Connect Timeout=1;Encrypt=False;TrustServerCertificate=True";
        await using var sp = InfrastructureHarness.Build(unreachable, new FakeDateTimeProvider(Now));
        await using var scope = sp.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<IAppDbContext>();
        var query = scope.ServiceProvider.GetRequiredService<IAsyncQueryExecutor>();

        var ex = await Assert.ThrowsAsync<DependencyUnavailableException>(() => query.ToListAsync(db.Users, CancellationToken.None));

        Assert.Equal(FailureReasonCodes.DatabaseUnavailable, ex.Code);
        Assert.DoesNotContain("127.0.0.1", ex.Message);
    }
}
