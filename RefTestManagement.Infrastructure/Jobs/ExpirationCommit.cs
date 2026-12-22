using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.IhfRules;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Jobs;

/// <summary>Fences a result and its outbox by the exact claim that started the bank call.</summary>
public sealed class ExpirationCommit(RefTestManagementContext db, Job claim, TimeProvider clock,
    BackgroundJobConfiguration? jobs)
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

    public async Task VerifyScoreAsync(Guid testId, long version, bool reserved, CancellationToken ct)
    {
        var budget = ScoringAttemptHandler.RequestTimeout + TimeSpan.FromSeconds(5);
        var eligible = db.RefTests.Where(t => t.Id == testId && t.Version == version &&
            t.Status == RefTestStatus.InProgress && !t.IsAnonymized);
        // The handler checked the exact deadline on this version before lookup.
        // Extensions and resets advance that version. Recomputing the cutoff in
        // provider SQL can round away sub-millisecond precision at equality.
        var reservation = reserved ? claim.Id : (Guid?)null;
        eligible = eligible.Where(t => t.PendingSubmissionId == reservation);
        if (!await eligible.AnyAsync(ct))
        {
            ScoringDiagnostics.Record("obsolete");
            throw new DbUpdateConcurrencyException();
        }

        var now = clock.GetUtcNow().UtcDateTime;
        if (claim.LockedUntil is not { } observed || observed <= now)
            throw Lost();

        if (observed <= now + budget)
        {
            // One conditional extension after the read, never a heartbeat. A lost
            // update reply cannot authorize a send or adopt a successor's version.
            var until = now.AddMinutes((jobs ?? new BackgroundJobConfiguration()).LockDurationMinutes);
            var updated = await Current(now)
                .Where(j => j.RefTestId == testId && j.LockedUntil == observed && eligible.Any())
                .ExecuteUpdateAsync(set => set
                    .SetProperty(j => j.LockedUntil, until)
                    .SetProperty(j => j.Version, j => j.Version + 1), ct);
            if (updated != 1) throw Lost();
            claim.ObserveExpirationRenewal(until);
            ScoringDiagnostics.Record("claim_renewed");
        }

        var through = clock.GetUtcNow().UtcDateTime + budget;
        if (!await Current(through).AnyAsync(j => j.RefTestId == testId && eligible.Any(), ct)
            || claim.LockedUntil <= clock.GetUtcNow().UtcDateTime + budget)
            throw Lost();
        ct.ThrowIfCancellationRequested();

        static ExpirationClaimLostException Lost()
        {
            ScoringDiagnostics.Record("claim_rejected");
            return new ExpirationClaimLostException();
        }
    }

    /// <summary>Quarantine the API reservation with the same ownership fence as worker failures.</summary>
    public async Task FailRedirectAsync(ScoringRedirectException error, CancellationToken ct)
    {
        var key = claim.ActiveExpirationKey;
        var now = clock.GetUtcNow().UtcDateTime;
        claim.MarkAsPermanentlyFailed(error.Message, now);
        var queue = new EfJobQueueStore(db, Microsoft.Extensions.Logging.Abstractions.NullLogger<EfJobQueueStore>.Instance);
        if (!await queue.SaveExpirationFailureAsync(claim, key, now, ct))
            throw new ExpirationClaimLostException();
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
