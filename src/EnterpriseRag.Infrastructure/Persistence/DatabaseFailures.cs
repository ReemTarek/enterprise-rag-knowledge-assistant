using EnterpriseRag.Application.Common;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace EnterpriseRag.Infrastructure.Persistence;

/// <summary>
/// Maps a failing or unreachable database to <see cref="DependencyUnavailableException"/> with the stable code
/// <see cref="FailureReasonCodes.DatabaseUnavailable"/>, so Application (which must not know EF or SqlClient types) can treat
/// it as a retryable infrastructure problem instead of a property of the document. The original exception is kept as the
/// inner exception for diagnostics but its message never reaches a reason code, audit entry or log line.
/// </summary>
internal static class DatabaseFailures
{
    public static bool IsDatabaseFailure(Exception ex) => ex is DbUpdateException or SqlException or TimeoutException;

    public static DependencyUnavailableException ToDependencyUnavailable(Exception ex) =>
        new(FailureReasonCodes.DatabaseUnavailable, ex);
}
