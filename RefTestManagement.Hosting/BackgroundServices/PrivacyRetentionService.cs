using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Handball.Belgium.RefTestManagement.Infrastructure.Queries;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Hosting.BackgroundServices;

public sealed class PrivacyRetentionService(
    IServiceScopeFactory scopeFactory,
    ILogger<PrivacyRetentionService> logger,
    PrivacyConfiguration privacyConfiguration,
    TimeProvider timeProvider) : PollingBackgroundService
{
    private const int AnonymizedRejectionRepairBatchSize = 500;

    protected override TimeSpan StartupDelay => TimeSpan.FromMinutes(1);

    protected override TimeSpan Interval => TimeSpan.FromDays(1);

    protected override Task RunOnceAsync(CancellationToken cancellationToken) =>
        RunDailyPassAsync(cancellationToken);

    internal async Task RunDailyPassAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = scopeFactory.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<ParticipantGroupPrivacyService>();
            var (expired, failed) = await service.ExpireAsync(cancellationToken);
            if (expired > 0) Report(() => GroupRetentionLog.Expired(logger, expired));
            if (failed > 0) Report(() => GroupRetentionLog.CandidatesFailed(logger, failed));
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            // A page or service failure must not suppress exam retention or expose contact data.
            Report(() => GroupRetentionLog.PassFailed(logger));
        }

        try
        {
            await EraseExpiredDataAsync(cancellationToken);
        }
        catch (Exception exception) when (!cancellationToken.IsCancellationRequested)
        {
            LogFailure(exception);
        }

        // Check for remaining sources after both retention passes. No failed tracked
        // change from an earlier pass may be saved by this sweep.
        cancellationToken.ThrowIfCancellationRequested();
        try
        {
            using var scope = scopeFactory.CreateScope();
            var service = scope.ServiceProvider.GetRequiredService<MailboxReviewMaintenance>();
            var result = await service.SweepAsync(timeProvider.GetUtcNow().UtcDateTime, cancellationToken);
            Report(() => MailboxRetentionLog.Completed(logger, result.Due, result.Overdue, result.Purged, result.Failed));
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            Report(() => MailboxRetentionLog.PassFailed(logger));
        }
    }

    // This pass reads and rewrites participant names and addresses, so an exception raised inside
    // it can quote them back.
    protected override void LogFailure(Exception exception) =>
        OperationalDiagnostic.Write(logger, DiagnosticCode.RetentionFailed, DiagnosticOperation.Retention);

    private static void Report(Action write)
    {
        try { write(); }
        catch (Exception)
        {
            // A missing log destination must not prevent the remaining erasure passes.
        }
    }

    private async Task EraseExpiredDataAsync(CancellationToken cancellationToken)
    {
        using var scope = scopeFactory.CreateScope();
        var context = scope.ServiceProvider.GetRequiredService<RefTestManagementContext>();
        var erasureService = scope.ServiceProvider.GetRequiredService<IRefTestPrivacyErasureService>();
        var cutoff = timeProvider.GetUtcNow().UtcDateTime.AddYears(-privacyConfiguration.RetentionYears);

        var candidateIds = await context.RefTests
            .Where(PrivacyRetentionQueries.IsDueForErasure(cutoff))
            .OrderBy(refTest => refTest.Id)
            .Select(refTest => refTest.Id)
            .ToListAsync(cancellationToken);

        var erasedCount = await ProcessCandidatesAsync(
            context,
            candidateIds,
            (refTestId, ct) => erasureService.EraseIfDueForRetentionAsync(refTestId, cutoff, ct),
            logger,
            cancellationToken);

        if (erasedCount > 0)
            ServiceLoggerMessages.LogPrivacyRetentionErased(logger, erasedCount);

        var repaired = await RepairAnonymizedRejectionReasonsAsync(
            context,
            erasureService,
            cancellationToken,
            logger);
        if (repaired > 0)
            ServiceLoggerMessages.LogPrivacyRetentionRepaired(logger, repaired);
    }

    internal static async Task<int> ProcessCandidatesAsync(
        RefTestManagementContext context,
        IReadOnlyCollection<Guid> candidateIds,
        Func<Guid, CancellationToken, Task<bool>> processCandidate,
        ILogger<PrivacyRetentionService>? logger,
        CancellationToken cancellationToken)
    {
        var completedCount = 0;
        foreach (var candidateId in candidateIds)
        {
            try
            {
                if (await processCandidate(candidateId, cancellationToken))
                    completedCount++;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // Discard failed tracked writes before the next candidate and never log exception
                // contents: database errors can include participant values.
                context.ChangeTracker.Clear();
                if (logger is not null)
                    OperationalDiagnostic.Write(logger, DiagnosticCode.RetentionFailed, DiagnosticOperation.Retention, count: 1);
            }
        }

        return completedCount;
    }

    internal static async Task<int> RepairAnonymizedRejectionReasonsAsync(
        RefTestManagementContext context,
        IRefTestPrivacyErasureService erasureService,
        CancellationToken cancellationToken,
        ILogger<PrivacyRetentionService>? logger = null)
    {
        // EraseAsync clears the residual reason, so the next daily run advances to the next page
        // without a durable cursor or selecting already-repaired rows again.
        var refTestIds = await context.RefTests
            .Where(refTest => refTest.IsAnonymized && refTest.RejectionReason != null)
            .OrderBy(refTest => refTest.Id)
            .Take(AnonymizedRejectionRepairBatchSize)
            .Select(refTest => refTest.Id)
            .ToListAsync(cancellationToken);

        return await ProcessCandidatesAsync(
            context,
            refTestIds,
            async (refTestId, ct) =>
            {
                var refTest = await context.RefTests
                    .SingleOrDefaultAsync(candidate => candidate.Id == refTestId, ct);
                if (refTest is null)
                    return false;

                await erasureService.EraseAsync(refTest, ErasureInitiator.Operator, ct);
                return true;
            },
            logger,
            cancellationToken);
    }
}

internal static partial class GroupRetentionLog
{
    [LoggerMessage(LogLevel.Information, "Erased {count} expired participant group memberships")]
    internal static partial void Expired(ILogger logger, int count);

    [LoggerMessage(LogLevel.Error, "Failed to clean up {count} expired participant group memberships")]
    internal static partial void CandidatesFailed(ILogger logger, int count);

    [LoggerMessage(LogLevel.Error, "Participant group retention pass failed")]
    internal static partial void PassFailed(ILogger logger);
}

internal static partial class MailboxRetentionLog
{
    [LoggerMessage(LogLevel.Information,
        "Mailbox review retention recorded {due} due, {overdue} overdue, {purged} purged, {failed} failed")]
    internal static partial void Completed(ILogger logger, int due, int overdue, int purged, int failed);

    [LoggerMessage(LogLevel.Error, "Mailbox review retention pass failed")]
    internal static partial void PassFailed(ILogger logger);
}
