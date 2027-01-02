using System.Data;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Persistence;

/// <summary>One isolated transaction per attempt, including the privacy checks and dispatch locks.</summary>
public sealed class EfRecipientCorrectionUnitOfWork(
    IDbContextFactory<RefTestManagementContext> factory,
    IRefTestInvitationTokenProtection protection,
    IDataProtectionProvider receiptKeys,
    TimeProvider clock,
    RefTestExpirationConfiguration expiration,
    BackgroundJobConfiguration jobs) : IRecipientCorrectionUnitOfWork
{
    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<RecipientCorrectionResult> ExecuteAsync(RecipientCorrection command, CancellationToken cancellationToken)
    {
        await using var coordinator = await factory.CreateDbContextAsync(cancellationToken);
        var strategy = coordinator.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(async ct =>
            {
                RecipientCorrectionResult? committing = null;
                try
                {
                    await using var db = await factory.CreateDbContextAsync(ct);
                    await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                    var attempt = await db.RefTests.SingleOrDefaultAsync(t => t.Id == command.Id, ct)
                        ?? throw new RefTestNotFoundException(command.Id);
                    var previous = attempt.Email;
                    var result = await ApplyAsync(db, attempt, command, ct);
                    await MailboxReviewService.SaveContactChangeAsync(db, [previous, attempt.Email], Now, ct);
                    // Materialization does not recover the invitation issued by this transaction.
                    // The domain constructor initializes an unrelated transient value on reads.
                    var stored = await db.RefTests.AsNoTracking().SingleAsync(t => t.Id == command.Id, ct);
                    committing = result with { Attempt = stored };
                    await tx.CommitAsync(ct);
                    return committing;
                }
                catch (Exception) when (committing != null)
                {
                    // A connection failure can lose the commit acknowledgement. Resolve against
                    // the renewed binding after disposing the writer, never by repeating a send.
                    using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                    await using var check = await factory.CreateDbContextAsync(timeout.Token);
                    var current = await check.RefTests.AsNoTracking()
                        .SingleOrDefaultAsync(t => t.Id == command.Id, timeout.Token);
                    if (current != null && current.Version == committing.Attempt.Version &&
                        current.Token == committing.Attempt.Token && current.Email == committing.Attempt.Email &&
                        current.FirstName == committing.Attempt.FirstName && current.LastName == committing.Attempt.LastName)
                        return committing;
                    if (current == null || current.Version != command.ExpectedVersion)
                        throw new RecipientCorrectionException(RecipientCorrectionException.Stale);
                    throw;
                }
            }, cancellationToken);
        }
        catch (DbUpdateConcurrencyException)
        {
            throw new RecipientCorrectionException(RecipientCorrectionException.Stale);
        }
    }

    private async Task<RecipientCorrectionResult> ApplyAsync(RefTestManagementContext db, RefTest attempt,
        RecipientCorrection command, CancellationToken ct)
    {
        var validity = expiration.ExpirationIfNotStarted;
        var changed = command.Validate(attempt, Now, validity);
        if (!changed)
        {
            attempt.UpdateBasicDetails(command.FirstName, command.LastName, command.Email);
            return new(attempt, RecipientCorrectionOutcome.Unchanged);
        }

        await RequireUnstartedHistoryAsync(db, attempt, ct);
        // A superseded edition can leave another unbound confirmation on the same attempt.
        // A bound start or later acknowledgement contradicts an unstarted history.
        var notices = await db.RefTestNoticeEvidence.Where(e => e.RefTestId == attempt.Id).ToListAsync(ct);
        if (notices.Any(e => e.StartedAtUtc.HasValue || e.Purpose != NoticePurpose.Confirmation))
            throw new RecipientCorrectionException(RecipientCorrectionException.Review);
        db.RefTestNoticeEvidence.RemoveRange(notices);
        await MailboxPrivacyCleanup.BeforeCorrectionAsync(db, attempt.Id, attempt.Email, command.Email, Now, ct);
        var invitations = await RecipientInvitationWork.RetireAsync(db, attempt, Now, ct, receiptKeys);
        attempt.UpdateBasicDetails(command.FirstName, command.LastName, command.Email);

        var now = Now;
        if (command.ResendInvitation)
            RefTestSchedulePolicy.EnsureCanInvite(attempt, now, validity);
        var dispatch = invitations.Stage(db, attempt, protection, now, validity, jobs.MaxAttempts, command.ResendInvitation);
        var outcome = dispatch switch
        {
            RecipientInvitationOutcome.Carried => RecipientCorrectionOutcome.Carried,
            RecipientInvitationOutcome.Requested => RecipientCorrectionOutcome.Requested,
            RecipientInvitationOutcome.Reconciliation => RecipientCorrectionOutcome.Reconciliation,
            _ when attempt.Status is RefTestStatus.PendingApproval or RefTestStatus.Rejected =>
                RecipientCorrectionOutcome.AwaitingApproval,
            _ when attempt.Status == RefTestStatus.Expired || attempt.IsExpired(validity, now) =>
                RecipientCorrectionOutcome.Ineligible,
            _ => RecipientCorrectionOutcome.Revoked
        };
        return new(attempt, outcome);
    }

    private static async Task RequireUnstartedHistoryAsync(RefTestManagementContext db, RefTest attempt, CancellationToken ct)
    {
        // Reset clears StartedAt. Require a contiguous creation stream containing only known
        // pre-start events, even when archived or redacted. Do not query actor or payload data.
        var id = attempt.Id.ToString();
        var history = await db.AuditEvents.IgnoreQueryFilters().AsNoTracking()
            .Where(e => e.StreamId == id).OrderBy(e => e.Version)
            .Select(e => new { e.Version, e.Type }).ToListAsync(ct);
        if (history.Count == 0 || history.Count < attempt.Version || history[0].Type != "RefTestCreated" ||
            history.Where((e, index) => e.Version != index + 1L).Any() ||
            history.Skip(1).Any(e => e.Type is not ("RefTestApproved" or "RefTestRejected" or
                "RefTestExpired" or "RefTestRevived" or "RefTestInvitationSent" or "RefTestTokenRegenerated" or
                "RefTestPrivacyNoticeAccepted" or "RefTestDetailsUpdated" or "RefTestConfigurationUpdated" or
                "RefTestNotificationSettingsUpdated" or "RefTestScheduleChanged" or "ScoringPolicyAdopted" or
                "RefTestPublicationAdopted")))
            throw new RecipientCorrectionException(RecipientCorrectionException.Review);
    }
}
