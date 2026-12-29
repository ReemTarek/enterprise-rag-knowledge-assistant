using EnterpriseRag.Application.Abstractions;
using Microsoft.EntityFrameworkCore;

namespace EnterpriseRag.Infrastructure.Persistence;

/// <summary>Runs Application-built queries with EF Core's async operators. A failing or unreachable database surfaces as <see cref="EnterpriseRag.Application.Common.DependencyUnavailableException"/> (<c>database_unavailable</c>).</summary>
public sealed class EfAsyncQueryExecutor : IAsyncQueryExecutor
{
    public Task<List<T>> ToListAsync<T>(IQueryable<T> query, CancellationToken cancellationToken) =>
        Guard(() => query.ToListAsync(cancellationToken));

    public Task<T?> FirstOrDefaultAsync<T>(IQueryable<T> query, CancellationToken cancellationToken) =>
        Guard(() => query.FirstOrDefaultAsync(cancellationToken));

    public Task<bool> AnyAsync<T>(IQueryable<T> query, CancellationToken cancellationToken) =>
        Guard(() => query.AnyAsync(cancellationToken));

    public Task<int> CountAsync<T>(IQueryable<T> query, CancellationToken cancellationToken) =>
        Guard(() => query.CountAsync(cancellationToken));

    private static async Task<TResult> Guard<TResult>(Func<Task<TResult>> run)
    {
        try
        {
            return await run();
        }
        catch (Exception ex) when (DatabaseFailures.IsDatabaseFailure(ex))
        {
            throw DatabaseFailures.ToDependencyUnavailable(ex);
        }
    }
}
