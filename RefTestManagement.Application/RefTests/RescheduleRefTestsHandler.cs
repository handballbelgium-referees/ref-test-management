using System.Security.Cryptography;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.ExamSessions;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.RefTests;

/// <summary>Omit the fingerprint to review. Confirm the same scope, version and proposal to write.</summary>
public sealed record RescheduleRefTestsCommand(Guid Id, long ExpectedVersion, RefTestScheduleRequest Schedule,
    string? PreviewFingerprint, bool IsExamSession, bool AcknowledgeReopening = false);

public sealed record ScheduleChangeResult(
    string? ErrorCode = null, string? PreviewFingerprint = null,
    RefTestSchedule? Previous = null, RefTestSchedule? Proposed = null,
    int AffectedCount = 0, int DeliveredCount = 0, int ExcludedCount = 0,
    bool IsOverride = false, bool Applied = false, bool RefreshFailed = false,
    LegacySchedule? LegacyPrevious = null, bool ReopeningRequired = false, bool AnswerKeyExposed = false);

/// <summary>Apply a reviewed change to a standalone test, an unlocked sitting, or one post-lock override.</summary>
/// <remarks>The staff entry point requires live feature admission for every preview and confirmation.
/// Internal schedule maintenance without that admission cannot opt anyone into automatic mail.</remarks>
public sealed class RescheduleRefTestsHandler(
    IRefTestScheduleUnitOfWork unitOfWork, IRefTestSubscriptionService subscriptions,
    TimeProvider clock, RefTestExpirationConfiguration configuration, Func<CancellationToken, Task<bool>> authorize,
    FeatureSelection? features = null)
{
    private const string Forbidden = "REFTEST_SCHEDULE_FORBIDDEN";
    private const string Conflict = "REFTEST_SCHEDULE_CONFLICT";
    private const string Closed = "REFTEST_SCHEDULE_CLOSED";
    private const string Invalid = "REFTEST_SCHEDULE_INVALID";
    private const string Busy = "REFTEST_SCHEDULE_BUSY";
    private const string Repair = "REFTEST_SCHEDULE_REPAIR_REQUIRED";

    public async Task<ScheduleChangeResult> HandleAsync(RescheduleRefTestsCommand command, CancellationToken ct)
    {
        if (!await authorize(ct))
            return new(Forbidden);
        if (features != null && !features.Available(command.IsExamSession
                ? SettingId.FeatureMoveSessionWindow : SettingId.FeatureMoveAttemptWindow))
            return new(FeatureAccess.Disabled);
        if (command.Id == Guid.Empty || command.ExpectedVersion < 1 || command.PreviewFingerprint is { Length: not 64 })
            return new(Invalid);

        var target = await unitOfWork.LoadAsync(command.Id, command.IsExamSession, ct);
        // Check the live grants again after loading the roster. Sample the decision clock
        // after that check so latency cannot turn a future opening into a backdated edit.
        if (target == null || command.PreviewFingerprint != null && !await authorize(ct))
            return new(Forbidden);

        var session = target.Session;
        var individual = command.IsExamSession ? null : target.Attempts.Single();
        if ((individual?.Version ?? session!.Version) != command.ExpectedVersion)
            return new(Conflict);
        if (command.IsExamSession && session!.RosterLockedAtUtc.HasValue ||
            individual != null && (!RefTestSchedulePolicy.IsEligible(individual.Status) ||
                                   session is { RosterLockedAtUtc: null }))
            return new(Closed);

        try
        {
            return await ReviewOrApplyAsync(command, target, individual, ct);
        }
        catch (RefTestValidationException)
        {
            return new(Invalid);
        }
        catch (RefTestScheduleConflictException)
        {
            return new(Conflict);
        }
    }

    private async Task<ScheduleChangeResult> ReviewOrApplyAsync(RescheduleRefTestsCommand command,
        ScheduleTarget target, RefTest? individual, CancellationToken ct)
    {
        var validity = configuration.ExpirationIfNotStarted;
        var defaults = target.Session == null ? null : RefTestSchedulePolicy.Effective(target.Session, validity);
        var previous = individual == null ? defaults! : RefTestSchedulePolicy.Effective(individual, validity);
        LegacySchedule? Legacy(RefTest attempt) => attempt.Schedule == null
            ? RefTestSchedulePolicy.Legacy(attempt.CreatedAt, attempt.ScheduledAt,
                attempt.SendInvitationsAutomatically, validity) : null;
        var legacy = individual != null ? Legacy(individual)
            : target.Session is { Settings.Schedule: null } old
                ? RefTestSchedulePolicy.Legacy(old.CreatedAtUtc, old.Settings.ScheduledAt,
                    old.Settings.SendAutomatedInvitations, validity) : null;
        var now = clock.GetUtcNow().UtcDateTime;
        var proposed = RefTestSchedulePolicy.ResolveEdit(command.Schedule, now, validity, previous, legacy);
        var isOverride = individual != null && defaults != null && defaults != proposed;
        var eligible = target.Attempts.Where(t => RefTestSchedulePolicy.IsEligible(t.Status)).OrderBy(t => t.Id).ToArray();
        // Moving an existing request is independent of new opt-ins. Check the entire sitting,
        // including defaults for later additions, before cancelling any existing invitation.
        if (proposed.Mode != InvitationMode.Disabled &&
            (command.IsExamSession && !target.Session!.Settings.SendAutomatedInvitations ||
             eligible.Any(attempt => !attempt.SendInvitationsAutomatically)))
        {
            if (features == null) return new(FeatureAccess.Unavailable);
            if (!features.Available(SettingId.FeatureChangeNotifications) ||
                !features.Available(SettingId.FeatureNewAutoInvitations))
                return new(FeatureAccess.Disabled);
        }
        var changes = new List<AttemptChange>();
        foreach (var attempt in eligible)
        {
            var current = RefTestSchedulePolicy.Effective(attempt, validity);
            var original = Legacy(attempt);
            if (current == proposed && (original == null || original.OpensAtUtc == current.OpensAtUtc &&
                original.StartBeforeUtc == current.StartBeforeUtc))
                continue;

            var invitations = target.Invitations[attempt.Id].ToArray();
            if (invitations.Any(i => i.Job.Status == JobStatus.Processing))
                return new(Busy);

            var request = Replacement(attempt, proposed, invitations);
            // A schedule edit may retime an authorized send, never silently enable mail
            // without a request. Staff must use the existing protected send or toggle flow.
            if (request == null && attempt.Status == RefTestStatus.Pending && !attempt.InvitationSentAt.HasValue &&
                proposed.Mode != InvitationMode.Disabled && (!attempt.SendInvitationsAutomatically || invitations.Length > 0))
                return new(Repair);
            if (request?.ExecuteAfter >= proposed.StartBeforeUtc)
                return new(Invalid);
            if (request != null && !unitOfWork.HasValidInvitation(attempt))
                return new(Repair);
            changes.Add(new(attempt, current, invitations, request, original));
        }

        // Bind the normalized proposal and the entire reviewed set, not just the visible roster page.
        // An omitted opening means "now at confirmation", so bind the choice, not a ticking preview.
        var fingerprint = Fingerprint(command, target, eligible, changes);
        var reopening = target.Session?.PublicationClosedAtUtc != null && (changes.Count != 0 || previous != proposed);
        var review = new ScheduleChangeResult(Previous: previous, Proposed: proposed,
            AffectedCount: changes.Count, DeliveredCount: changes.Count(c => c.Attempt.InvitationSentAt.HasValue),
            ExcludedCount: target.TotalCount - eligible.Length, IsOverride: isOverride, LegacyPrevious: legacy,
            ReopeningRequired: reopening, AnswerKeyExposed: reopening && target.Session!.AnswerKeyExposed);

        if (command.PreviewFingerprint is null)
            return review with { PreviewFingerprint = fingerprint };
        if (command.PreviewFingerprint != fingerprint || command.AcknowledgeReopening && !reopening)
            return new(Conflict);
        if (reopening && !command.AcknowledgeReopening)
            return review with { ErrorCode = "REFTEST_REOPEN_REQUIRED", PreviewFingerprint = fingerprint };
        if (changes.Count == 0 && previous == proposed)
            return review;

        if (target.Session is { } session)
        {
            if (reopening)
                session.ReopenPublication(await unitOfWork.GetClosedCycleAsync(session, ct), now);
            else
                session.TouchPublication(now);
        }

        if (command.IsExamSession)
            target.Session!.ChangeSchedule(previous, proposed, now, changes.Count, legacy);
        foreach (var change in changes)
        {
            change.Attempt.ChangeSchedule(change.Previous, proposed, now, isOverride, change.Legacy);
            foreach (var invitation in change.Invitations)
                invitation.Job.Cancel("Invitation superseded by a schedule change.", now);
            if (change.Request is { } request)
                await unitOfWork.StageInvitationAsync(change.Attempt, request.Intent, request.ExecuteAfter, ct);
        }

        // A large roster must not commit an already closed window.
        if (proposed.StartBeforeUtc <= clock.GetUtcNow().UtcDateTime)
            return new(Closed);
        await unitOfWork.CommitAsync(ct);

        // A disconnected subscriber cannot turn an already committed edit into a retryable write.
        var refreshFailed = target.Session != null && !await TryPublishAsync(
            () => subscriptions.PublishExamSessionRescheduledAsync(target.Session.Id, ct));
        foreach (var change in changes)
            refreshFailed |= !await TryPublishAsync(() => subscriptions.PublishRefTestRescheduledAsync(change.Attempt.Id, ct));
        return review with { Applied = true, RefreshFailed = refreshFailed };
    }

    private static async Task<bool> TryPublishAsync(Func<Task> publish)
    {
        try
        {
            await publish();
            return true;
        }
        catch (Exception)
        {
            // Keep notifying other changed IDs even when this particular transport failed.
            return false;
        }
    }

    private static string Fingerprint(RescheduleRefTestsCommand command, ScheduleTarget target,
        RefTest[] eligible, List<AttemptChange> changes)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(new
        {
            command.Id, command.IsExamSession, command.ExpectedVersion, command.Schedule,
            Session = SessionReopening.Snapshot(target.Session), target.TotalCount,
            Attempts = eligible.Select(t => new { t.Id, t.Version, Delivered = t.InvitationSentAt.HasValue }),
            Changes = changes.Select(c => new
            {
                c.Attempt.Id,
                Jobs = c.Invitations.OrderBy(i => i.Job.Id).Select(i => new { i.Job.Id, i.Job.Version })
            })
        });
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    // Only carry forward an existing request for this credential. Editing dates never
    // issues a fresh credential, requests a resend or grants manual delivery rights.
    private static Delivery? Replacement(RefTest attempt, RefTestSchedule proposed, ScheduleInvitation[] invitations)
    {
        if (attempt.Status != RefTestStatus.Pending || attempt.InvitationSentAt.HasValue)
            return null;

        Delivery? automatic = null;
        foreach (var invitation in invitations)
        {
            var payload = invitation.Payload;
            if (payload == null || payload.RefTestId != attempt.Id || payload.TokenHash != attempt.Token ||
                payload.ScheduleRevision != attempt.ScheduleRevision ||
                (payload.Intent == null && attempt.ScheduleRevision.HasValue))
                continue;
            if (payload.Intent == InvitationIntent.Manual)
                return new(InvitationIntent.Manual, proposed.Mode == InvitationMode.Disabled
                    ? invitation.Job.ExecuteAfter : null);
            if (payload.Intent is null or InvitationIntent.Automatic && attempt.SendInvitationsAutomatically &&
                proposed.Mode != InvitationMode.Disabled)
                automatic = new(InvitationIntent.Automatic, null);
        }
        return automatic;
    }

    private sealed record Delivery(InvitationIntent Intent, DateTime? ExecuteAfter);
    private sealed record AttemptChange(RefTest Attempt, RefTestSchedule Previous,
        ScheduleInvitation[] Invitations, Delivery? Request, LegacySchedule? Legacy);
}
