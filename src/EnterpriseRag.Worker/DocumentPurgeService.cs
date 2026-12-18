using EnterpriseRag.Application.Documents;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Worker;

/// <summary>
/// Runs <see cref="PurgeDeletedDocumentsHandler"/> once at start and then every <see cref="StorageOptions.PurgeIntervalMinutes"/>,
/// each time in a fresh DI scope. Logs counts only (never names, keys or paths) and survives any failure of a run.
/// </summary>
public sealed class DocumentPurgeService(
    IServiceScopeFactory scopeFactory,
    StorageOptions options,
    ILogger<DocumentPurgeService> logger) : BackgroundService
{
    /// <summary>One purge run. Returns the counts, or null when the run failed (already logged).</summary>
    public async Task<PurgeResult?> RunOnceAsync(CancellationToken ct)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var result = await scope.ServiceProvider.GetRequiredService<PurgeDeletedDocumentsHandler>().HandleAsync(ct);
            if (result.DocumentsPurged > 0 || result.ObjectsDeleted > 0 || result.Failures > 0)
            {
                logger.LogInformation(
                    "Document purge finished: {DocumentsPurged} documents purged, {ObjectsDeleted} objects deleted, {Failures} failures",
                    result.DocumentsPurged, result.ObjectsDeleted, result.Failures);
            }

            return result;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex)
        {
            // Type only: exception messages can carry connection strings or paths.
            logger.LogError("Document purge run failed ({ExceptionType}); retrying at the next interval", ex.GetType().Name);
            return null;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await RunOnceAsync(stoppingToken);

        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(options.PurgeIntervalMinutes));
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                await RunOnceAsync(stoppingToken);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
    }
}
