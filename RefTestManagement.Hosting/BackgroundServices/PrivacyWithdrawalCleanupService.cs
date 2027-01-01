using System.Data;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.Security;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Queries;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Hosting.BackgroundServices;

/// <summary>Reconciles incomplete withdrawal batches and clears expired or completed data.</summary>
public sealed class PrivacyWithdrawalCleanupService(
    IServiceProvider serviceProvider,
    PrivacyChallengeConfiguration configuration,
    ILogger<PrivacyWithdrawalCleanupService> logger) : PollingBackgroundService
{
    private const int BatchSize = 500;
    private static readonly IComparer<byte[]> LookupOrder = Comparer<byte[]>.Create(
        (left, right) => left.AsSpan().SequenceCompareTo(right));

    protected override TimeSpan Interval => TimeSpan.FromMinutes(configuration.CleanupIntervalMinutes);

    protected override async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        using var scope = serviceProvider.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RefTestManagementContext>();
        var requestService = scope.ServiceProvider.GetRequiredService<IPrivacyWithdrawalRequestService>();
        await RunCleanupCycleAsync(context, requestService, DateTime.UtcNow, logger, cancellationToken);
    }

    // Challenge rows retain participant addresses and protected keys until they expire.
    protected override void LogFailure(Exception exception) =>
        logger.LogError("Privacy-withdrawal cleanup failed.");

    internal static async Task RunCleanupCycleAsync(
        RefTestManagementContext context,
        IPrivacyWithdrawalRequestService requestService,
        DateTime now,
        ILogger<PrivacyWithdrawalCleanupService> logger,
        CancellationToken cancellationToken)
    {
        var recoveredBatches = 0;
        try
        {
            recoveredBatches = await requestService.ReconcileIncompleteBatchesAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // Reconciliation and the retention purges below share this scoped context. A failure
            // after the rollback leaves its staged replacement job and batch/target edits tracked as
            // Added/Modified, so the next SaveChanges would flush them outside the transaction that
            // validated them (or keep failing on them) and block the purges. Discard them first.
            context.ChangeTracker.Clear();
            logger.LogError("Privacy-withdrawal reconciliation failed.");
        }

        var expiredChallenges = await ClearExpiredChallengesAsync(context, now, cancellationToken);
        var completedTargets = await ClearCompletedBatchTargetsAsync(context, cancellationToken);
        await ClearExpiredExamSessionMatchesAsync(context, now, cancellationToken);

        if (recoveredBatches > 0)
            logger.LogInformation(
                "Requeued {Count} incomplete privacy-withdrawal batches",
                recoveredBatches);
        if (expiredChallenges > 0)
            logger.LogInformation("Cleared {Count} expired privacy-withdrawal challenges", expiredChallenges);
        if (completedTargets > 0)
            logger.LogInformation("Cleared {Count} completed privacy-withdrawal targets", completedTargets);
    }

    internal static async Task<int> ClearExpiredExamSessionMatchesAsync(
        RefTestManagementContext context,
        DateTime now,
        CancellationToken cancellationToken)
    {
        for (var pass = 0; ; pass++)
        {
            var due = await ExamSessionRetryCleanupQueries.DueForCleanup(context.ExamSessionEntries, now)
                .Take(BatchSize)
                .ToListAsync(cancellationToken);
            if (due.Count == 0)
                return 0;

            var keys = new SortedSet<byte[]>(LookupOrder);
            var changed = 0;
            foreach (var entry in due)
            {
                var key = entry.EmailLookupKey;
                if (!entry.ClearExpiredMatch(now)) continue;
                changed++;
                if (key is not null) keys.Add(key);
            }

            try
            {
                if (changed > 0) await SaveExpiredPageAsync(context, keys, now, cancellationToken);
                return changed;
            }
            catch (DbUpdateException) when (pass == 0 && !cancellationToken.IsCancellationRequested)
            {
                // A concurrent retry, withdrawal or sweep may win the row or audit version.
                // This is the last step in the worker scope. Re-select one fresh bounded page.
                context.ChangeTracker.Clear();
            }
        }
    }

    internal static async Task<int> ClearExpiredChallengesAsync(
        RefTestManagementContext context,
        DateTime now,
        CancellationToken cancellationToken)
    {
        var expiredChallenges = await context.PrivacyWithdrawalChallenges
            .Where(PrivacyWithdrawalCleanupQueries.IsDueForChallengeCleanup(now))
            .OrderBy(challenge => challenge.ExpiresAt)
            .Take(BatchSize)
            .ToListAsync(cancellationToken);

        var keys = new SortedSet<byte[]>(LookupOrder);
        var changed = 0;
        foreach (var challenge in expiredChallenges)
        {
            var email = challenge.Email;
            if (!challenge.ClearExpiredChallenge(now)) continue;
            changed++;
            if (!string.IsNullOrWhiteSpace(email))
                keys.Add(TokenService.HashBytes(PrivacyWithdrawalChallenge.NormalizeEmail(email)));
        }

        if (changed > 0)
            await SaveExpiredPageAsync(context, keys, now, cancellationToken);

        return changed;
    }

    private static async Task SaveExpiredPageAsync(RefTestManagementContext context, SortedSet<byte[]> keys,
        DateTime now, CancellationToken cancellationToken)
    {
        // The selected rows carry optimistic versions. Flush them before checking for
        // the last source, then commit both changes together or discard the whole page.
        var started = false;
        try
        {
            await context.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
            {
                if (started) throw new InvalidOperationException("Expired privacy entries must be reselected.");
                await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
                started = true;
                await context.SaveChangesAsync(token);
                foreach (var key in keys)
                    await MailboxReviewMaintenance.RemoveOrphanAsync(context, key, now, token);
                if (context.ChangeTracker.HasChanges()) await context.SaveChangesAsync(token);
                await tx.CommitAsync(token);
            }, cancellationToken);
        }
        catch
        {
            context.ChangeTracker.Clear();
            throw;
        }
    }

    internal static async Task<int> ClearCompletedBatchTargetsAsync(
        RefTestManagementContext context,
        CancellationToken cancellationToken)
    {
        var completedTargets = await context.PrivacyWithdrawalBatchTargets
            .Where(target => context.PrivacyWithdrawalBatches
                .Any(batch => batch.Id == target.BatchId && batch.CompletedAt != null))
            .Where(target => target.HeldAtUtc == null && target.MailboxReviewRequirementId == null)
            .Where(target => target.PrivatelyHandledAtUtc != null || target.RetryExhaustedAt == null
                             || context.PrivacyWithdrawalBatches.Any(batch =>
                                 batch.Id == target.BatchId
                                 && batch.LatestJobId != null
                                 && context.Jobs.Any(job => job.Id == batch.LatestJobId
                                                            && job.Status == JobStatus.Failed)))
            .OrderBy(target => target.CompletedAt)
            .Take(BatchSize)
            .ToListAsync(cancellationToken);

        if (completedTargets.Count == 0)
            return 0;

        context.PrivacyWithdrawalBatchTargets.RemoveRange(completedTargets);
        await context.SaveChangesWithRetryAsync(cancellationToken);
        return completedTargets.Count;
    }
}
