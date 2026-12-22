using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.IhfRules;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Jobs;

/// <summary>Fences a result and its outbox by the exact claim that started the bank call.</summary>
public sealed class ExpirationCommit(RefTestManagementContext db, Job claim, TimeProvider clock)
{
    public bool Committed { get; private set; }

    internal static IQueryable<Job> Owned(RefTestManagementContext context, Guid id, long version,
        string? key, DateTime now) =>
        context.Jobs.Where(j => j.Id == id && j.Version == version && j.JobType == JobType.RefTestExpiration
            && j.Status == JobStatus.Processing && j.ActiveExpirationKey == key && j.LockedUntil > now);

    private IQueryable<Job> Current(DateTime now) =>
        Owned(db, claim.Id, claim.Version, claim.ActiveExpirationKey, now);

    public async Task VerifyAsync(Guid testId, long version, CancellationToken ct)
    {
        if (!await Current(clock.GetUtcNow().UtcDateTime).AnyAsync(ct))
            throw new ExpirationClaimLostException();
        if (!await db.RefTests.AnyAsync(t => t.Id == testId && t.Version == version && !t.IsAnonymized, ct))
            throw new DbUpdateConcurrencyException();
    }

    public async Task VerifyScoreAsync(Guid testId, long version, CancellationToken ct)
    {
        // After question lookup leave room for the bank timeout and a short commit.
        // Never start remote work under a nearly exhausted claim. The worker will
        // reclaim this same job after expiry, subject to the existing attempt cap.
        if (!await db.RefTests.AnyAsync(t => t.Id == testId && t.Version == version && !t.IsAnonymized, ct))
        {
            ScoringDiagnostics.Record("obsolete");
            throw new DbUpdateConcurrencyException();
        }
        var through = clock.GetUtcNow().UtcDateTime.Add(ScoringAttemptHandler.RequestTimeout).AddSeconds(5);
        if (!await Current(through).AnyAsync(ct))
        {
            ScoringDiagnostics.Record("claim_rejected");
            throw new ExpirationClaimLostException();
        }
    }

    public async Task SaveScoreAsync(CancellationToken ct)
    {
        var staged = db.ChangeTracker.Entries<Job>().Any(e =>
            e.State == EntityState.Added && e.Entity.JobType == JobType.ResultEmail && e.Entity.RefTestId == claim.RefTestId);
        await SaveAsync(ct);
        ScoringDiagnostics.Record("committed");
        if (staged) ScoringDiagnostics.Record("automatic_result_staged");
    }

    private Task<int> CloseAsync(DateTime now, CancellationToken ct) =>
        Current(now).ExecuteUpdateAsync(set => set
            .SetProperty(j => j.Status, JobStatus.Completed)
            .SetProperty(j => j.CompletedAt, now)
            .SetProperty(j => j.LockedUntil, (DateTime?)null)
            .SetProperty(j => j.ActiveExpirationKey, (string?)null)
            .SetProperty(j => j.ErrorMessage, (string?)null)
            .SetProperty(j => j.Version, j => j.Version + 1), ct);

    public async Task<ExpirationOutcome> RetireAsync(CancellationToken ct) =>
        await CloseAsync(clock.GetUtcNow().UtcDateTime, ct) == 1
            ? ExpirationOutcome.Obsolete : ExpirationOutcome.LostClaim;

    public async Task SaveAsync(CancellationToken ct)
    {
        // EF guards the assessment by its original version. Losing either write rolls back both.
        // On an ambiguous commit only the immediate successor of this claim proves success.
        await db.Database.CreateExecutionStrategy().ExecuteInTransactionAsync(
            async token =>
            {
                if (await CloseAsync(clock.GetUtcNow().UtcDateTime, token) != 1)
                {
                    ScoringDiagnostics.Record("lost_at_commit");
                    throw new ExpirationClaimLostException();
                }
                await db.SaveChangesAsync(acceptAllChangesOnSuccess: false, token);
            },
            token => db.Jobs.AnyAsync(j => j.Id == claim.Id && j.Version == claim.Version + 1
                && j.Status == JobStatus.Completed, token), ct);
        Committed = true;
        db.ChangeTracker.AcceptAllChanges();
    }
}

public sealed class ExpirationClaimLostException : Exception;
