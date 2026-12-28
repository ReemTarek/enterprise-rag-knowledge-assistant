using EnterpriseRag.Application.Abstractions;
using EnterpriseRag.Application.Common;
using EnterpriseRag.Application.Indexing;
using EnterpriseRag.Domain.Documents;
using EnterpriseRag.Infrastructure.Persistence;
using EnterpriseRag.Shared.Options;
using Microsoft.EntityFrameworkCore;

namespace EnterpriseRag.Infrastructure.Ingestion;

/// <summary>
/// The Worker queue on SQL. A claim loads the aggregate, runs the domain transition
/// (<see cref="Document.StartProcessing"/>, which counts the attempt) and saves; the version row's row version makes a second
/// claimer of the same version fail with a <see cref="ConflictException"/>, and it simply tries the next candidate. The save
/// happens BEFORE the caller parses anything, so a document that crashes the whole process still burns an attempt and ends
/// Failed after <see cref="IngestionOptions.MaxAttempts"/> instead of crash-looping forever.
/// </summary>
public sealed class SqlIngestionQueue(AppDbContext db, IngestionOptions options) : IIngestionQueue
{
    private const int CandidatesPerClaim = 25;

    public async Task<IngestionJob?> ClaimNextAsync(DateTime utcNow, CancellationToken ct)
    {
        var transient = FailureReasonCodes.TransientCodes.ToArray();
        var maxAttempts = options.MaxAttempts;

        var candidates = await (
            from v in db.DocumentVersions.AsNoTracking()
            join d in db.Documents on v.DocumentId equals d.Id // soft-deleted documents are filtered out
            where db.KnowledgeBases.Any(k => k.Id == d.KnowledgeBaseId) // and so are soft-deleted knowledge bases
            where v.Status == DocumentVersionStatus.Uploaded
                || (v.Status == DocumentVersionStatus.Failed
                    && v.Sha256 != null
                    && v.ErrorCode != null && transient.Contains(v.ErrorCode)
                    && v.ProcessingAttempts < maxAttempts
                    && v.NextAttemptAt != null && v.NextAttemptAt <= utcNow)
            orderby v.CreatedAt, v.Id
            select new { v.Id, v.DocumentId, v.KnowledgeBaseId })
            .Take(CandidatesPerClaim)
            .ToListAsync(ct);

        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            var document = await db.Documents.Include(d => d.Versions).SingleOrDefaultAsync(d => d.Id == candidate.DocumentId, ct);
            var version = document?.Versions.FirstOrDefault(v => v.Id == candidate.Id);
            if (document is null || version is null || !IsEligible(version, utcNow))
            {
                db.ChangeTracker.Clear();
                continue; // another claimer got there first, or the document is gone
            }

            try
            {
                document.StartProcessing(version.Id, utcNow);
                await db.SaveChangesAsync(ct);
                return new IngestionJob(candidate.KnowledgeBaseId, candidate.DocumentId, candidate.Id, version.ProcessingAttempts);
            }
            catch (ConflictException)
            {
                // Lost the race (row version) or the content hash is already active in this knowledge base: next candidate.
                db.ChangeTracker.Clear();
            }
        }

        return null;
    }

    public async Task<int> RequeueStaleAsync(DateTime utcNow, TimeSpan claimTimeout, CancellationToken ct)
    {
        var cutoff = utcNow - claimTimeout;
        var stale = await db.DocumentVersions.AsNoTracking()
            .Where(v => v.Status == DocumentVersionStatus.Processing && v.ProcessingStartedAt != null && v.ProcessingStartedAt < cutoff)
            .OrderBy(v => v.ProcessingStartedAt)
            .Select(v => new { v.Id, v.DocumentId })
            .ToListAsync(ct);

        var requeued = 0;
        foreach (var item in stale)
        {
            ct.ThrowIfCancellationRequested();
            var document = await db.Documents.IgnoreQueryFilters().Include(d => d.Versions).SingleOrDefaultAsync(d => d.Id == item.DocumentId, ct);
            var version = document?.Versions.FirstOrDefault(v => v.Id == item.Id);
            if (document is null || version is null || version.Status != DocumentVersionStatus.Processing || version.ProcessingStartedAt >= cutoff)
            {
                db.ChangeTracker.Clear();
                continue;
            }

            try
            {
                document.FailProcessing(item.Id, FailureReasonCodes.WorkerLost, utcNow);
                await db.SaveChangesAsync(ct);
                requeued++;
            }
            catch (ConflictException)
            {
                db.ChangeTracker.Clear(); // the run finished (or touched its heartbeat) at the same moment: leave it alone
            }
        }

        return requeued;
    }

    private bool IsEligible(DocumentVersion v, DateTime utcNow) =>
        v.Status == DocumentVersionStatus.Uploaded
        || (v.Status == DocumentVersionStatus.Failed
            && v.Sha256 is not null
            && v.ErrorCode is not null && FailureReasonCodes.IsTransient(v.ErrorCode)
            && v.ProcessingAttempts < options.MaxAttempts
            && v.NextAttemptAt is { } next && next <= utcNow);
}
