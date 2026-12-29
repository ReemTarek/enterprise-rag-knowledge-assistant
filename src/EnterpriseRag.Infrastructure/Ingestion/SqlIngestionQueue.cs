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
    private const int MaxRounds = 20;

    public async Task<IngestionJob?> ClaimNextAsync(DateTime utcNow, CancellationToken ct)
    {
        // A window of candidates can consist entirely of versions that are rejected as duplicates (terminal, so they leave the
        // candidate set); then the next window is read, bounded so a pathological backlog cannot keep one pass busy forever.
        for (var round = 0; round < MaxRounds; round++)
        {
            var (job, rejected) = await ClaimFromWindowAsync(utcNow, ct);
            if (job is not null || rejected == 0)
            {
                return job;
            }
        }

        return null;
    }

    private async Task<(IngestionJob? Job, int Rejected)> ClaimFromWindowAsync(DateTime utcNow, CancellationToken ct)
    {
        var transient = FailureReasonCodes.TransientCodes.ToArray();
        var maxAttempts = options.MaxAttempts;
        var rejected = 0;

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
                return (new IngestionJob(candidate.KnowledgeBaseId, candidate.DocumentId, candidate.Id, version.ProcessingAttempts), rejected);
            }
            catch (ConflictException ex) when (ex.Message == AppDbContext.DuplicateDocumentContentMessage)
            {
                // The content hash is active in this knowledge base through another version: this one can never be indexed.
                // Failing it terminally takes it out of the candidate set; skipping it would block the queue head forever.
                db.ChangeTracker.Clear();
                if (await RejectDuplicateAsync(candidate.DocumentId, candidate.Id, utcNow, ct))
                {
                    rejected++;
                }
            }
            catch (ConflictException)
            {
                db.ChangeTracker.Clear(); // lost the race for this version (row version): next candidate
            }
        }

        return (null, rejected);
    }

    private async Task<bool> RejectDuplicateAsync(Guid documentId, Guid versionId, DateTime utcNow, CancellationToken ct)
    {
        try
        {
            var document = await db.Documents.Include(d => d.Versions).SingleOrDefaultAsync(d => d.Id == documentId, ct);
            var version = document?.Versions.FirstOrDefault(v => v.Id == versionId);
            if (document is null || version is null || !IsEligible(version, utcNow))
            {
                return false;
            }

            document.RejectDuplicateContent(versionId, FailureReasonCodes.DuplicateContent);
            await db.SaveChangesAsync(ct);
            return true;
        }
        catch (ConflictException)
        {
            db.ChangeTracker.Clear(); // someone else changed it: it is no longer a stuck candidate of ours
            return false;
        }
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
