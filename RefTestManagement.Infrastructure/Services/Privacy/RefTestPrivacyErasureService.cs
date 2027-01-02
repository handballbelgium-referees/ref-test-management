using System.Text.Json;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Queries;
using Microsoft.EntityFrameworkCore;
// Aliased: this namespace also has its own RefTestStartedEvent/RefTestCompletedEvent records
// (see RefTestSubscriptionService.cs) used only for publishing GraphQL subscriptions — distinct
// from the domain/audit events of the same name below.
using DomainEvents = Handball.Belgium.RefTestManagement.Domain.RefTests.Events;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Services;

public sealed class RefTestPrivacyErasureService(RefTestManagementContext context, TimeProvider? timeProvider = null)
    : IRefTestPrivacyErasureService
{
    private static readonly JsonSerializerOptions JobPayloadOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    /// <summary>
    /// Event types raised for anonymous, token-based participant actions (see
    /// <see cref="AuditSaveChangesInterceptor"/>) whose actor fields may contain the holder's
    /// identity, including legacy notice events. The stream ID already scopes them to this RefTest.
    /// </summary>
    private static readonly HashSet<string> ParticipantActorEventTypes =
    [
        DomainEvents.RefTestStartedEvent.EventType,
        DomainEvents.RefTestPrivacyNoticeAcceptedEvent.EventType,
        DomainEvents.RefTestPrivacyNoticeAcknowledgedEvent.EventType,
        DomainEvents.RefTestCompletedEvent.EventType
    ];

    public Task EraseAndDeleteAsync(
        RefTest refTest,
        ErasureInitiator initiator,
        CancellationToken cancellationToken = default) =>
        EraseInTransactionAsync(refTest.Id, initiator, cancellationToken, refTest, deleting: true);

    /// <summary>
    /// Removes the RefTest row and cancels any job still referencing it. Assumes an ambient
    /// transaction owned by the caller.
    /// </summary>
    private async Task DeleteCoreAsync(RefTest refTest, CancellationToken ct)
    {
        // Cancel any job still waiting to run or already in flight (e.g. a scheduled
        // invitation/result/report email) so nothing gets sent out referencing a record that's
        // about to be gone. Report payloads are required to carry RefTestId for this association.
        var cancellableJobs = await FindCancellableJobsAsync(refTest.Id, ct);

        foreach (var job in cancellableJobs)
            job.Cancel(JobDiagnosticCode.JobCancelled, timeProvider?.GetUtcNow().UtcDateTime);

        refTest.MarkDeleted();
        context.RefTests.Remove(refTest);
        await context.SaveChangesAsync(ct);
    }

    public Task EraseAsync(
        RefTest refTest,
        ErasureInitiator initiator,
        CancellationToken cancellationToken = default) =>
        EraseInTransactionAsync(refTest.Id, initiator, cancellationToken, refTest);

    public Task<bool> EraseWithdrawalAsync(
        RefTest refTest,
        PrivacyWithdrawalBatchTarget target,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        return EraseInTransactionAsync(refTest.Id, ErasureInitiator.Participant, cancellationToken, refTest, withdrawal: target);
    }

    public Task<bool> EraseIfDueForRetentionAsync(
        Guid refTestId,
        DateTime cutoff,
        CancellationToken cancellationToken = default) =>
        EraseInTransactionAsync(refTestId, ErasureInitiator.Operator, cancellationToken, cutoff: cutoff);

    private async Task<bool> EraseInTransactionAsync(
        Guid id, ErasureInitiator initiator, CancellationToken cancellationToken,
        RefTest? supplied = null, bool deleting = false, DateTime? cutoff = null,
        PrivacyWithdrawalBatchTarget? withdrawal = null)
    {
        // Never adopt a newer claim or stronger authority during a retry of the original transaction.
        var claimVersion = withdrawal?.Version;
        var authority = withdrawal?.Authority;
        var batchId = withdrawal?.BatchId;
        var strategy = context.Database.CreateExecutionStrategy();
        try
        {
            return await strategy.ExecuteAsync(cancellationToken, EraseAsync);
        }
        catch (DbUpdateException ex) when (!cancellationToken.IsCancellationRequested &&
            (ex is DbUpdateConcurrencyException || ex.Entries.Any(e => e.Entity is AuditEvent)))
        {
            // A close or release may have staged another delivery. Reload the whole decision,
            // including the retention predicate, within a new transaction. The first conflicting
            // write may be the audit stream version instead of the aggregate revision.
            return await strategy.ExecuteAsync(cancellationToken, EraseAsync);
        }

        async Task<bool> EraseAsync(CancellationToken ct)
        {
            try
            {
                // Erasure and optional deletion commit together. A failed delete must never
                // leave an anonymized test whose original participant cannot be identified.
                await using var transaction = await context.Database.BeginTransactionAsync(System.Data.IsolationLevel.Serializable, ct);
                if (withdrawal != null)
                {
                    if (withdrawal.RefTestId != id || !await context.PrivacyWithdrawalBatches.AsNoTracking()
                            .AnyAsync(b => b.Id == batchId && b.CompletedAt == null, ct))
                        return false;

                    // This also discards a rolled-back hold if a concurrency error forced a retry.
                    await context.Entry(withdrawal).ReloadAsync(ct);
                    if (context.Entry(withdrawal).State == EntityState.Detached ||
                        withdrawal.BatchId != batchId || withdrawal.RefTestId != id ||
                        withdrawal.Version != claimVersion || withdrawal.Authority != authority ||
                        withdrawal.CompletedAt != null || withdrawal.PrivatelyHandledAtUtc != null ||
                        withdrawal.HeldAtUtc != null || withdrawal.MailboxReviewRequirementId != null ||
                        withdrawal.RetryExhaustedAt != null || withdrawal.NextAttemptAt != null ||
                        withdrawal.ErasureStartedAt == null || withdrawal.AttemptCount == 0)
                        return false;
                }

                var session = await ExamSessionLifecycle.LoadGuardAsync(context, context.RefTests.Where(t => t.Id == id), ct);
                var refTest = supplied ?? await context.RefTests.SingleOrDefaultAsync(t => t.Id == id, ct);
                if (refTest is null)
                    return false;

                // Both retention candidates and tracked entities may be stale. In particular a
                // retry must compare against the original rejection reason after a rollback.
                await context.Entry(refTest).ReloadAsync(ct);
                if (context.Entry(refTest).State == EntityState.Detached)
                {
                    // A worker must never publish an unmodified caller snapshot as anonymized
                    // when another writer has deleted the test since it was loaded.
                    if (supplied != null && withdrawal is null)
                        throw new RefTestNotFoundException(id);
                    return false;
                }
                if (cutoff.HasValue && !PrivacyRetentionQueries.IsDueForErasure(cutoff.Value).Compile()(refTest))
                    return false;

                if (withdrawal != null)
                {
                    // An earlier attempt may have committed before the worker could publish.
                    if (refTest.IsAnonymized) return true;
                    if (!await CanEraseWithdrawalAsync(refTest, withdrawal, ct))
                    {
                        await context.SaveChangesAsync(ct);
                        await transaction.CommitAsync(ct);
                        return false;
                    }
                }

                if (refTest.ExamSessionEntryId.HasValue && session is null)
                    throw new RefTestNotFoundException(id);
                await EraseCoreAsync(refTest, session, initiator, ct, deleting);
                if (deleting)
                    await DeleteCoreAsync(refTest, ct);

                await transaction.CommitAsync(ct);
                return true;
            }
            catch
            {
                // A rollback does not undo tracked changes or pending events. Bulk deletion
                // reuses this scope for the next ID, and the execution strategy can retry this ID.
                // Keep the worker's independently saved withdrawal target tracked so it can
                // record completion if the execution strategy retries this operation.
                supplied?.ClearDomainEvents();
                foreach (var entry in context.ChangeTracker.Entries().Where(e =>
                    e.Entity is RefTest test && test.Id == id ||
                    e.Entity is RefTestNoticeEvidence proof && proof.RefTestId == id ||
                    e.Entity is ExamSession or ExamSessionEntry or ResultDeliveryIntent or Job or MailDispatchReceipt
                        or AuditEvent or PersonalDataExportRequest
                        or PrivacyWithdrawalChallenge or MailboxReviewRequirement
                        or PrivacyWithdrawalBatchTarget { HeldAtUtc: not null }).ToArray())
                    entry.State = EntityState.Detached;
                throw;
            }
        }
    }

    private async Task<bool> CanEraseWithdrawalAsync(
        RefTest refTest, PrivacyWithdrawalBatchTarget target, CancellationToken ct)
    {
        if (target.Authority == PrivacyWithdrawalAuthority.SingleExam)
            return true;

        // A legacy target's origin cannot be inferred from its batch size. Preserve it for
        // private handling even if only one name remains on this mailbox.
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        var mailbox = target.Authority == PrivacyWithdrawalAuthority.Mailbox;
        var decision = await MailboxReviewService.StageAsync(context, refTest.Email, now, ct,
            mailbox ? null : MailboxReviewReason.ConflictingRecords);
        if (mailbox && decision.HasRecords && !decision.RequiresReview) return true;

        if (decision.RequirementId is not { } requirementId)
            throw new InvalidOperationException("Withdrawal authority could not be established.");
        // Discovery normally interrupts this claim along with every other affected target.
        // Also bind this exact claim if a legacy record could not be narrowed by its lookup key.
        if (target.MailboxReviewRequirementId != requirementId &&
            !target.HoldForReview(requirementId, now, returnCurrentAttempt: true))
            throw new InvalidOperationException("Withdrawal review could not be recorded.");
        return false;
    }

    /// <summary>
    /// Redacts the RefTest and its audit trail in place, and cancels any job still referencing it.
    /// Also repairs legacy rejection copies when the RefTest is already anonymized. Assumes an
    /// ambient transaction owned by the caller.
    /// </summary>
    private async Task EraseCoreAsync(
        RefTest refTest, ExamSession? session, ErasureInitiator initiator, CancellationToken ct, bool deleting = false)
    {
        var wasAlreadyAnonymized = refTest.IsAnonymized;
        var erasedParticipantEmail = refTest.Email;
        ParticipantContact? previous = null;
        if (!wasAlreadyAnonymized)
        {
            try
            {
                previous = ParticipantContact.Create(refTest.FirstName, refTest.LastName, erasedParticipantEmail);
            }
            catch (ParticipantGroupException)
            {
                // Malformed legacy data must never prevent erasure. Invalidate the ambiguous key.
            }
        }

        // The anonymization event is attributed to whoever triggered the erasure. For the
        // participant's own withdraw-consent request that is the RefTest holder — by the time
        // the event is written, Anonymize() has already replaced the name and email in memory,
        // so the captured actor is the erased placeholder identity and must be redacted like
        // any other participant-attributed event. For a staff delete or the retention service
        // it is the administrator or "System", and redacting it would destroy the only record
        // of who performed the erasure.
        HashSet<string> participantActorEventTypes = initiator == ErasureInitiator.Participant
            ? [.. ParticipantActorEventTypes, DomainEvents.RefTestAnonymizedEvent.EventType]
            : ParticipantActorEventTypes;

        var refTestId = refTest.Id.ToString();

        // Cancel any job still waiting to run or already in flight (e.g. a scheduled
        // invitation/result email) so nothing gets sent out referencing the erased data.
        // Completed jobs are not cancelled; related approval-decision payloads are scrubbed below.
        var cancellableJobs = await FindCancellableJobsAsync(refTest.Id, ct);

        foreach (var job in cancellableJobs)
        {
            job.Cancel(JobDiagnosticCode.JobCancelled, timeProvider?.GetUtcNow().UtcDateTime);
            // Reservation may have installed a key after this context loaded the claim.
            context.Entry(job).Property(j => j.ProtectedRecipientKey).IsModified = true;
        }

        // Redact personal data in place, keep the record and its audit trail for accountability.
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        var outstanding = await context.ResultDeliveryIntents.Where(i => i.RefTestId == refTest.Id &&
            (i.Status == ResultDeliveryStatus.Queued || i.Status == ResultDeliveryStatus.InFlight)).ToListAsync(ct);
        foreach (var intent in outstanding)
        {
            // An in-flight provider call may have succeeded. Erasure must not authorize its retry.
            var changedAt = now < intent.UpdatedAtUtc ? intent.UpdatedAtUtc : now;
            if (intent.Status == ResultDeliveryStatus.InFlight)
                intent.MarkForReconciliation(changedAt);
            else
                intent.Cancel(changedAt);
        }
        if (refTest.ExamSessionEntryId is { } entryId && (deleting || !wasAlreadyAnonymized))
        {
            // A retried transaction must not reuse the previous attempt's uncommitted disposition.
            var tracked = context.ExamSessionEntries.Local.FirstOrDefault(e => e.Id == entryId);
            if (tracked != null)
                context.Entry(tracked).State = EntityState.Detached;
            var entry = await context.ExamSessionEntries.SingleAsync(e => e.Id == entryId, ct);
            var reason = initiator == ErasureInitiator.Participant
                ? ExamEntryDisposition.Withdrawn
                : deleting ? ExamEntryDisposition.Removed : ExamEntryDisposition.Anonymized;
            entry.Exclude(reason, now);
            session!.TouchPublication(now);
        }

        // Retention and withdrawal leave the attempt in place. Keep only the proof used for
        // actual starts across its cycles. A physical deletion cascades to the remaining rows.
        var notices = await context.RefTestNoticeEvidence.Where(e => e.RefTestId == refTest.Id).ToListAsync(ct);
        foreach (var evidence in notices)
        {
            if (evidence.Purpose == NoticePurpose.Confirmation && evidence.StartedAtUtc.HasValue)
                evidence.Anonymize();
            else
                context.RefTestNoticeEvidence.Remove(evidence);
        }

        refTest.Anonymize(now);
        if (wasAlreadyAnonymized)
            await context.SaveChangesAsync(ct);
        else
            await MailboxReviewService.SaveContactChangeAsync(context, [erasedParticipantEmail], now, ct);
        await EraseDispatchBindingsAsync(refTest.Id, cancellableJobs, ct);

        // An already-anonymized row no longer has the participant's real address with which to
        // find these separate requests. They were cleared during the original erasure.
        if (!wasAlreadyAnonymized)
        {
            var address = PrivacyWithdrawalChallenge.NormalizeEmail(erasedParticipantEmail);
            if (previous is not null &&
                (await ParticipantGroupPrivacyQueries.MatchesAsync(context, address, ct)).Count != 0)
                await MailboxPrivacyCleanup.AfterRemovalAsync(context, [previous], now, ct);
            else
            {
                await MailboxPrivacyCleanup.ClearExportsAsync(context, [address], now, ct);
                await MailboxPrivacyCleanup.ClearWithdrawalAsync(context, address, now, ct);
            }
        }

        var auditEvents = await context.AuditEvents
            .Where(e => e.StreamId == refTestId)
            .ToListAsync(ct);

        foreach (var auditEvent in auditEvents)
        {
            var redacted = AuditPiiRedactor.RedactData(auditEvent.Data, auditEvent.Type);
            if (redacted != auditEvent.Data)
                context.Entry(auditEvent).Property(e => e.Data).CurrentValue = redacted;

            // Preserve staff/system attribution and the neutral actor on newer notice events.
            // Older participant events may carry the holder's identity, regardless of name changes.
            if (!participantActorEventTypes.Contains(auditEvent.Type))
                continue;
            if (auditEvent.Type is DomainEvents.RefTestPrivacyNoticeAcceptedEvent.EventType
                    or DomainEvents.RefTestPrivacyNoticeAcknowledgedEvent.EventType &&
                auditEvent.ActorName == "Participant" && auditEvent.ActorEmail.Length == 0)
                continue;

            context.Entry(auditEvent).Property(e => e.ActorName).CurrentValue = AuditPiiRedactor.RedactedValue;
            context.Entry(auditEvent).Property(e => e.ActorEmail).CurrentValue = AuditPiiRedactor.RedactedValue;
        }

        await RedactApprovalDecisionJobPayloadsAsync(refTest.Id, ct);
        await context.SaveChangesAsync(ct);
    }

    private async Task RedactApprovalDecisionJobPayloadsAsync(Guid refTestId, CancellationToken ct)
    {
        var id = refTestId.ToString();

        // Keep this repair scoped to one RefTest's approval-decision jobs rather than sweeping
        // the job table. Deliberately include every status: completed and failed jobs retain their
        // payloads until normal cleanup, and may still contain the rejection text.
        var candidateJobs = await context.Jobs
            .Where(job => job.JobType == JobType.ApprovalDecisionEmail && job.Payload.Contains(id))
            .ToListAsync(ct);

        foreach (var job in candidateJobs)
        {
            try
            {
                var payload = JsonSerializer.Deserialize<ApprovalDecisionEmailPayload>(job.Payload, JobPayloadOptions);
                if (payload is null)
                    continue;

                var redactedPayload = payload.RedactRejectionReasonFor(refTestId);
                if (ReferenceEquals(payload, redactedPayload))
                    continue;

                context.Entry(job).Property(j => j.Payload).CurrentValue =
                    JsonSerializer.Serialize(redactedPayload, JobPayloadOptions);
            }
            catch (JsonException)
            {
                // If a malformed approval payload mentions this RefTest, discard its unreadable
                // contents rather than risk retaining rejection text. Keep its lifecycle status.
                context.Entry(job).Property(j => j.Payload).CurrentValue = string.Empty;
            }
        }
    }

    // Cancel first to exclude new reservations, then unlink pending, sent and uncertain deliveries
    // inside the same transaction. Retain the non-personal terminal status for reconciliation.
    private async Task EraseDispatchBindingsAsync(Guid refTestId, List<Job> cancelled, CancellationToken ct)
    {
        var id = refTestId.ToString();
        var linked = await context.Jobs.Where(job =>
            (job.RefTestId == refTestId || job.Payload.ToLower().Contains(id)) &&
            (job.ProtectedRecipientKey != null || context.MailDispatchReceipts.Any(r => r.JobId == job.Id)))
            .ToListAsync(ct);
        var ids = linked.Concat(cancelled).Select(job => job.Id).Distinct().ToArray();
        if (ids.Length == 0) return;
        foreach (var job in linked)
            context.Entry(job).Property(j => j.ProtectedRecipientKey).CurrentValue = null;
        await context.MailDispatchReceipts.Where(r => ids.Contains(r.JobId)).ExecuteDeleteAsync(ct);
    }

    private async Task<List<Job>> FindCancellableJobsAsync(Guid refTestId, CancellationToken ct)
    {
        var id = refTestId.ToString();
        return await context.Jobs
            .Where(job => (job.Status == JobStatus.Pending || job.Status == JobStatus.Processing)
                          && (job.RefTestId == refTestId || job.Payload.ToLower().Contains(id)))
            .ToListAsync(ct);
    }
}
