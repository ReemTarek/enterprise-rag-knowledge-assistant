using System.ComponentModel.DataAnnotations;

namespace EnterpriseRag.Shared.Options;

/// <summary>Worker ingestion and extraction limits (section <c>Ingestion</c>; env <c>Ingestion__PollIntervalSeconds</c> ...).</summary>
public sealed class IngestionOptions
{
    public const string SectionName = "Ingestion";

    [Range(1, 3600)]
    public int PollIntervalSeconds { get; set; } = 5;

    /// <summary>A <c>Processing</c> version older than this is considered abandoned and is re-queued or failed.</summary>
    [Range(1, 1440)]
    public int ClaimTimeoutMinutes { get; set; } = 15;

    [Range(1, 20)]
    public int MaxAttempts { get; set; } = 3;

    [Range(0, 3600)]
    public int RetryBackoffSeconds { get; set; } = 30;

    /// <summary>Upper bound on bytes read or inflated while extracting one document (DOCX part, TXT, buffered PDF) and on extracted text.</summary>
    [Range(1024, int.MaxValue)]
    public long MaxExtractedBytes { get; set; } = 52_428_800;

    [Range(1, 100_000)]
    public int MaxPages { get; set; } = 2000;

    /// <summary>Chunks embedded per request and vectors upserted per request.</summary>
    [Range(1, 256)]
    public int BatchSize { get; set; } = 32;

    [Range(1, 3600)]
    public int ExtractionTimeoutSeconds { get; set; } = 120;

    /// <summary>The reconcile pass looks at documents with any processing activity or deletion within this many hours.</summary>
    [Range(1, 8760)]
    public int OrphanWindowHours { get; set; } = 72;

    /// <summary>Minimum minutes between reconcile passes (a pass also runs right after a stale sweep failed or re-queued something).</summary>
    [Range(1, 1440)]
    public int ReconcileIntervalMinutes { get; set; } = 10;

    /// <summary>File touched by the Worker process for the container healthcheck; empty disables it. Proves process and thread-pool liveness only, not loop progress.</summary>
    public string HeartbeatPath { get; set; } = "/tmp/worker-heartbeat";
}
