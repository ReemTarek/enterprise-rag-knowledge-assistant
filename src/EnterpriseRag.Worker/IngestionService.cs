using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Indexing;
using EnterpriseRag.Shared.Options;

namespace EnterpriseRag.Worker;

/// <summary>What one pass of the ingestion loop did.</summary>
public enum IngestionIteration
{
    /// <summary>Nothing was waiting.</summary>
    Idle,

    /// <summary>A version was claimed and handled (indexed, failed with a code, or skipped) or its handler blew up and was contained.</summary>
    Handled,

    /// <summary>The index or the vector store is not usable (model changed, no collection, Qdrant down): nothing was claimed.</summary>
    Paused,
}

/// <summary>
/// The Worker's indexing loop: touch the heartbeat, make sure the active index matches the live embedding options (otherwise
/// claim nothing), sweep stale <c>Processing</c> versions at most once a minute, claim one version and index it in a fresh DI
/// scope. A failing job (any exception) never stops the loop; shutdown leaves the claimed version in <c>Processing</c> for the
/// stale sweep. Logs carry ids, counts and codes only - never document text, file names or exception messages.
/// </summary>
public sealed class IngestionService(
    IServiceScopeFactory scopeFactory,
    IngestionOptions options,
    IDateTimeProvider clock,
    ILogger<IngestionService> logger) : BackgroundService
{
    private static readonly TimeSpan MinuteGate = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(30);

    private DateTime _lastHousekeeping = DateTime.MinValue;
    private DateTime _lastPausedLog = DateTime.MinValue;
    private DateTime _lastReconcile = DateTime.MinValue;

    /// <summary>One pass. Exposed for tests; <see cref="ExecuteAsync"/> repeats it.</summary>
    public async Task<IngestionIteration> RunOnceAsync(CancellationToken ct)
    {
        TouchHeartbeat();
        var now = clock.UtcNow;
        var housekeeping = now - _lastHousekeeping >= MinuteGate;

        if (!await IndexIsUsableAsync(housekeeping, now, ct))
        {
            return IngestionIteration.Paused;
        }

        if (housekeeping)
        {
            _lastHousekeeping = now;
            var swept = await SweepAsync(now, ct);
            if (swept > 0 || now - _lastReconcile >= TimeSpan.FromMinutes(options.ReconcileIntervalMinutes))
            {
                _lastReconcile = now;
                await ReconcileAsync(ct);
            }
        }

        await using var scope = scopeFactory.CreateAsyncScope();
        IngestionJob? job;
        try
        {
            job = await scope.ServiceProvider.GetRequiredService<IIngestionQueue>().ClaimNextAsync(now, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError("Claiming the next document failed ({ExceptionType}); retrying", ex.GetType().Name);
            return IngestionIteration.Idle;
        }

        if (job is null)
        {
            return IngestionIteration.Idle;
        }

        try
        {
            var outcome = await scope.ServiceProvider.GetRequiredService<IndexDocumentVersionHandler>().HandleAsync(job, ct);
            logger.LogInformation(
                "Document {DocumentId} version {VersionId} attempt {Attempt}: {Outcome} {Code} ({Chunks} chunks)",
                job.DocumentId, job.VersionId, job.Attempt, outcome.Kind, outcome.Code, outcome.ChunkCount);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw; // shutting down: the version stays Processing and the stale sweep re-queues it
        }
        catch (Exception ex)
        {
            // Type only: messages can carry connection strings or fragments of a document. The version stays Processing
            // (attempt already counted) and the stale sweep fails it with worker_lost, so a poison job cannot loop forever.
            logger.LogError(
                "Indexing document {DocumentId} version {VersionId} attempt {Attempt} failed unexpectedly ({ExceptionType})",
                job.DocumentId, job.VersionId, job.Attempt, ex.GetType().Name);
        }

        return IngestionIteration.Handled;
    }

    /// <summary>
    /// Checks the active index against the live options on every pass (SQL only) and, once a minute, ensures the vector
    /// collection exists (it is re-created after a Qdrant volume reset). A changed embedding model or a vanished Active collection
    /// starts (or resumes) the index rebuild first: re-embedding every indexed document into a new collection can take long and
    /// happens inside this pass, so nothing is claimed meanwhile and queries are refused as an index mismatch until it is
    /// validated and activated. False means: claim nothing this pass.
    /// </summary>
    private async Task<bool> IndexIsUsableAsync(bool ensureCollection, DateTime now, CancellationToken ct)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var indexes = scope.ServiceProvider.GetRequiredService<IndexConfigurationService>();
            var modelChanged = false;
            try
            {
                await indexes.GetActiveAsync(ct);
            }
            catch (IndexMismatchException mismatch)
            {
                if (mismatch.Reason is IndexMismatchException.EmbeddingModelChanged or IndexMismatchException.EmbeddingDimensionsChanged)
                {
                    modelChanged = true;
                }
                else if (!ensureCollection)
                {
                    throw; // no active index yet: only the once-a-minute pass creates it
                }
            }

            if (modelChanged || ensureCollection)
            {
                var rebuild = scope.ServiceProvider.GetRequiredService<RebuildIndexHandler>();
                if (await rebuild.HandleAsync(ct))
                {
                    logger.LogWarning("The vector index was rebuilt and a new index configuration is active");
                }
                else if (rebuild.Pending)
                {
                    LogPaused(rebuild.LastFailureCode ?? "index_rebuild_pending", now);
                    return false;
                }
            }

            if (ensureCollection)
            {
                await indexes.EnsureActiveAsync(ct);
            }
            else
            {
                await indexes.GetActiveAsync(ct);
            }

            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            var code = ex switch
            {
                IndexMismatchException mismatch => mismatch.Reason,
                DependencyUnavailableException unavailable => unavailable.Code,
                InvalidOperationException invalid when invalid.Message.StartsWith("vector_", StringComparison.Ordinal) => invalid.Message,
                _ => FailureReasonCodes.Unexpected,
            };
            LogPaused(code, now);
            return false;
        }
    }

    private void LogPaused(string code, DateTime now)
    {
        if (now - _lastPausedLog >= MinuteGate)
        {
            _lastPausedLog = now;
            logger.LogWarning("Indexing is paused: the index or vector store is not usable ({Code}); no documents are claimed", code);
        }
    }

    /// <summary>Returns how many stale versions the sweep re-queued or failed (0 when it failed itself).</summary>
    private async Task<int> SweepAsync(DateTime now, CancellationToken ct)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var requeued = await scope.ServiceProvider.GetRequiredService<IIngestionQueue>()
                .RequeueStaleAsync(now, TimeSpan.FromMinutes(options.ClaimTimeoutMinutes), ct);
            if (requeued > 0)
            {
                logger.LogWarning("Stale sweep marked {Count} abandoned document versions as {Code}", requeued, FailureReasonCodes.WorkerLost);
            }

            return requeued;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError("Stale sweep failed ({ExceptionType}); retrying next minute", ex.GetType().Name);
            return 0;
        }
    }

    /// <summary>
    /// Removes or switches off the vectors of versions that must not be queryable (a stale sweep's final worker_lost, supersede
    /// leftovers, deleted documents). An outage only means "again at the next pass"; SQL state is never changed by it.
    /// </summary>
    private async Task ReconcileAsync(CancellationToken ct)
    {
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var result = await scope.ServiceProvider.GetRequiredService<ReconcileVectorsHandler>().HandleAsync(ct);
            if (result.VersionsCleaned > 0 || result.Failures > 0)
            {
                logger.LogInformation("Vector reconcile cleaned {Cleaned} versions with {Failures} failures", result.VersionsCleaned, result.Failures);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError("Vector reconcile failed ({ExceptionType}); retrying at the next pass", ex.GetType().Name);
        }
    }

    /// <summary>Touches the file the container healthcheck looks at. Disabled by an empty path; failures are never fatal.</summary>
    private void TouchHeartbeat()
    {
        if (string.IsNullOrWhiteSpace(options.HeartbeatPath))
        {
            return;
        }

        try
        {
            var directory = Path.GetDirectoryName(options.HeartbeatPath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            if (File.Exists(options.HeartbeatPath))
            {
                File.SetLastWriteTimeUtc(options.HeartbeatPath, DateTime.UtcNow);
            }
            else
            {
                File.WriteAllBytes(options.HeartbeatPath, []);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException or ArgumentException)
        {
            logger.LogDebug("Heartbeat file could not be written ({ExceptionType})", ex.GetType().Name);
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // A long job must not make the container look dead: the heartbeat also ticks while a document is being indexed.
        var heartbeat = Task.Run(async () =>
        {
            using var timer = new PeriodicTimer(HeartbeatInterval);
            try
            {
                while (await timer.WaitForNextTickAsync(stoppingToken))
                {
                    TouchHeartbeat();
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, CancellationToken.None);

        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                var result = IngestionIteration.Idle;
                try
                {
                    result = await RunOnceAsync(stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception ex)
                {
                    logger.LogError("Ingestion pass failed ({ExceptionType}); continuing", ex.GetType().Name);
                }

                if (result != IngestionIteration.Handled)
                {
                    await Task.Delay(TimeSpan.FromSeconds(options.PollIntervalSeconds), stoppingToken).ContinueWith(_ => { }, CancellationToken.None);
                }
            }
        }
        finally
        {
            await heartbeat;
        }
    }
}
