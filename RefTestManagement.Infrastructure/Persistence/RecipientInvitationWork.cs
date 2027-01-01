using System.Security.Cryptography;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Persistence;

internal enum RecipientInvitationOutcome { Deferred, Requested, Carried, Reconciliation }

/// <summary>
/// Retire the old invitation inside the correction transaction, before renewing the credential.
/// Only a demonstrably unsent commitment may cross the change of mailbox.
/// </summary>
internal sealed class RecipientInvitationWork
{
    // Match JobPayload's strict number handling, including for pre-index payloads.
    private static readonly JsonSerializerOptions PayloadOptions = new() { PropertyNameCaseInsensitive = true };
    private readonly Guid _id;
    private readonly string _binding;
    private readonly string? _protected;
    private readonly bool _delivered;
    private bool _reconcile;
    private InvitationIntent? _intent;
    private DateTime _due;
    private DateTime? _heldUntil;
    private int _attempts;

    private RecipientInvitationWork(RefTest attempt)
    {
        _id = attempt.Id;
        _binding = attempt.Token;
        _protected = attempt.ProtectedInvitationToken;
        _delivered = attempt.InvitationSentAt.HasValue;
    }

    internal static async Task<RecipientInvitationWork> RetireAsync(
        RefTestManagementContext db, RefTest attempt, DateTime now, CancellationToken ct,
        IDataProtectionProvider? receiptKeys = null)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Invitation retirement requires the correction transaction.");

        var work = new RecipientInvitationWork(attempt);
        var candidates = await db.Jobs.AsNoTracking().Where(j => j.JobType == JobType.InvitationEmail &&
                (j.RefTestId == attempt.Id || j.RefTestId == null) && j.Status != JobStatus.Cancelled)
            .OrderBy(j => j.Id).ToListAsync(ct);
        foreach (var candidate in candidates)
        {
            InvitationEmailPayload? payload;
            try
            {
                payload = JsonSerializer.Deserialize<InvitationEmailPayload>(candidate.Payload, PayloadOptions);
            }
            catch (JsonException)
            {
                payload = null;
            }

            // Do not infer the owner of unreadable pre-index work.
            if (candidate.RefTestId == null && payload?.RefTestId != attempt.Id) continue;
            var active = candidate.Status is JobStatus.Pending or JobStatus.Processing;
            var job = candidate;
            if (active)
            {
                // Both first reservation and retry take this row before touching a slot. The
                // initial freeze does not advance Version, so re-read the binding under the lock.
                var locked = await db.Jobs.Where(j => j.Id == candidate.Id && j.Version == candidate.Version &&
                        j.Status == candidate.Status && j.JobType == JobType.InvitationEmail)
                    .ExecuteUpdateAsync(setters => setters.SetProperty(j => j.Version, j => j.Version), ct);
                if (locked != 1) throw new DbUpdateConcurrencyException("Invitation claim changed.");
                job = await db.Jobs.SingleAsync(j => j.Id == candidate.Id, ct);
                await db.Entry(job).ReloadAsync(ct);
            }
            var invalid = payload == null || payload.RefTestId != attempt.Id ||
                payload.TokenHash is not { Length: 64 } || !payload.TokenHash.All(char.IsAsciiHexDigitUpper);
            var sameBinding = !invalid && payload!.TokenHash == attempt.Token;
            if (!active && !invalid && !sameBinding) continue;
            var slots = await db.MailDispatchReceipts.Where(r => r.JobId == job.Id).ToListAsync(ct);
            var uncertain = invalid || job.Disposition == JobDisposition.ReconciliationRequired ||
                slots.Any(r => r.State is DispatchState.Reserved or DispatchState.Uncertain) ||
                (!work._delivered && slots.Any(r => r.State == DispatchState.Accepted)) ||
                (job.ProtectedRecipientKey == null ? slots.Count != 0 : slots.Count != 1) ||
                (slots.Count == 1 && slots[0].State == DispatchState.Ready &&
                    (receiptKeys == null || !MailDispatchReceiptStore.MatchesRecipient(receiptKeys, job, slots[0].Slot, attempt.Email))) ||
                (job.Status == JobStatus.Completed && !work._delivered) ||
                (job.ProtectedRecipientKey == null && job.Disposition == JobDisposition.None &&
                 (job.Status == JobStatus.Processing || job.Attempts > 0) && !work._delivered);
            if (uncertain && (invalid || sameBinding)) work._reconcile = true;
            if (!active) continue;

            if (!uncertain && sameBinding && !work._delivered &&
                slots.All(r => r.State == DispatchState.Ready) && payload!.ScheduleRevision == attempt.ScheduleRevision &&
                (payload.Intent != null || !attempt.ScheduleRevision.HasValue))
            {
                var intent = payload.Intent ?? InvitationIntent.Automatic;
                if (intent == InvitationIntent.Manual || intent == InvitationIntent.Automatic && attempt.SendInvitationsAutomatically)
                {
                    if (intent == InvitationIntent.Manual || work._intent == null) work._intent = intent;
                    if (job.ExecuteAfter > work._due) work._due = job.ExecuteAfter;
                    if (job.HeldUntil > (work._heldUntil ?? DateTime.MinValue)) work._heldUntil = job.HeldUntil;
                    // Charge a lapsed processing lease just as normal reclaim would. A held
                    // pending job and a live claim interrupted by this edit keep their budget.
                    var expiredClaim = job.Status == JobStatus.Processing && !(job.LockedUntil > now);
                    work._attempts = Math.Max(work._attempts, job.Attempts + (expiredClaim ? 1 : 0));
                }
            }

            foreach (var slot in slots.Where(r => r.State == DispatchState.Ready))
                slot.Transition(DispatchState.Retired, now);
            job.RetireDelivery(uncertain ? JobDisposition.ReconciliationRequired : JobDisposition.Obsolete, now);
        }
        return work;
    }

    internal RecipientInvitationOutcome Stage(RefTestManagementContext db, RefTest attempt,
        IRefTestInvitationTokenProtection protection, DateTime now, TimeSpan validity, int maxAttempts, bool request)
    {
        if (db.Database.CurrentTransaction == null || attempt.Id != _id || attempt.Token == _binding ||
            attempt.ProtectedInvitationToken != null)
            throw new InvalidOperationException("Expected a renewed invitation in the correction transaction.");

        var eligible = !attempt.IsAnonymized && attempt.Status == RefTestStatus.Pending && !attempt.IsExpired(validity, now);
        if (request && (!_delivered || !eligible || _reconcile))
            throw new RefTestValidationException("Replacement invitation unavailable.");
        if (_reconcile) return RecipientInvitationOutcome.Reconciliation;
        if (!eligible || !request && (_intent == null || _attempts >= maxAttempts))
            return RecipientInvitationOutcome.Deferred;
        if (!request && !ValidCommitment(protection)) return RecipientInvitationOutcome.Reconciliation;

        var due = RefTestWindow.PlannedInvitationAt(attempt) ?? now;
        if (due < now) due = now;
        if (!request && _due > due) due = _due;
        if (due >= RefTestWindow.From(attempt, validity).StartBeforeUtc)
        {
            if (request) throw new RefTestValidationException("Replacement invitation unavailable.");
            return RecipientInvitationOutcome.Deferred;
        }
        var job = JobEnqueueService.StageInvitation(db, attempt, protection,
            request ? InvitationIntent.Manual : _intent!.Value, due, now);
        if (request) return RecipientInvitationOutcome.Requested;
        job.PreserveInvitationLimits(_attempts, _heldUntil);
        return RecipientInvitationOutcome.Carried;
    }

    private bool ValidCommitment(IRefTestInvitationTokenProtection protection)
    {
        if (string.IsNullOrEmpty(_protected)) return false;
        try
        {
            var token = protection.Unprotect(_protected);
            return RefTest.IsValidTokenFormat(token) && RefTest.HashToken(token) == _binding;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return false;
        }
    }
}
