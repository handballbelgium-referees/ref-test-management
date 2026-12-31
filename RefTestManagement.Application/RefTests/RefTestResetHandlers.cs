using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.ExamSessions;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.RefTests;

/// <summary>A requested RefTest that could not be reset or revived, and why.</summary>
public sealed record RefTestItemFailure(Guid RefTestId, Exception Exception, bool AlreadyPublished = false);

/// <param name="RefTest">The RefTest after it was saved.</param>
/// <param name="OldStatus">The status before the reset.</param>
public sealed record ResetRefTest(RefTest RefTest, RefTestStatus OldStatus);

/// <param name="Reset">Reset RefTests, in request order.</param>
public sealed record ResetRefTestsOutcome(IReadOnlyList<ResetRefTest> Reset, IReadOnlyList<RefTestItemFailure> Failures);

/// <param name="Revived">Revived RefTests, in request order.</param>
public sealed record ReviveRefTestsOutcome(IReadOnlyList<RefTest> Revived, IReadOnlyList<RefTestItemFailure> Failures);

/// <summary>Read the current unsent invitation before cancelling work or changing its revision.</summary>
public delegate Task<(InvitationIntent Intent, DateTime ExecuteAfter)?> FindRetakeInvitationAsync(
    RefTest attempt, CancellationToken cancellationToken);

/// <summary>Validate the retake against the original dates before resetting the creation anchor or the results.</summary>
internal readonly record struct RetakeWindow(RefTestSchedule? Original, RefTestSchedule? Replacement)
{
    /// <summary>Inspect all bindings before the per-item transaction loop can commit a sibling.</summary>
    public static async Task RequireAllowedAsync(FeatureSelection features, IReadOnlyList<RefTest> attempts,
        RefTestScheduleRequest? replacement, bool rotates, bool discretionary, FindRetakeInvitationAsync? findPending,
        CancellationToken ct)
    {
        if (replacement != null)
        {
            FeatureAccess.Require(features, SettingId.FeatureMoveAttemptWindow);
            if (replacement.Mode != InvitationMode.Disabled && attempts.Any(t => !t.SendInvitationsAutomatically))
                FeatureAccess.Require(features, SettingId.FeatureChangeNotifications, SettingId.FeatureNewAutoInvitations);
        }
        if (!rotates) return;
        if (discretionary)
            FeatureAccess.Require(features, SettingId.FeatureRotateLink);

        foreach (var attempt in attempts)
        {
            if (attempt.InvitationSentAt.HasValue)
            {
                // Hard reset and revival must issue a secure replacement. Optional rotations
                // additionally request a fresh delivery, unlike a restaged outstanding intent.
                FeatureAccess.Require(features, SettingId.FeatureDispatchInvitations);
                if (discretionary)
                    FeatureAccess.Require(features, SettingId.FeatureRequestInvitations);
            }
            else if (!features.Available(SettingId.FeatureDispatchInvitations))
            {
                try
                {
                    if (findPending != null && await findPending(attempt, ct) == null)
                        continue;
                }
                catch (RefTestScheduleConflictException)
                {
                    // A worker still owns the original handoff. Its acceptance is unresolved.
                }
                throw new SettingsValidationException(FeatureAccess.Disabled, SettingId.FeatureDispatchInvitations);
            }
        }
    }

    public static RetakeWindow Prepare(
        RefTest attempt, DateTime now, TimeSpan validity, int count,
        RefTestScheduleRequest? replacement, long? expectedVersion, bool canReschedule, bool reopening)
    {
        if (replacement is not null)
        {
            if (!canReschedule)
                throw new UnauthorizedAccessException();
            if (count != 1 || expectedVersion is null or < 1)
                throw new RefTestValidationException("A replacement window requires one attempt and its current version.");
            if (expectedVersion != attempt.Version)
                throw new RefTestScheduleConflictException();
        }
        else if (expectedVersion.HasValue)
            throw new RefTestValidationException("Supply an expected version only with a replacement window.");

        // A closed sitting needs explicit replacement dates even for an unscheduled legacy row.
        var current = attempt.Schedule;
        if (current is null && (attempt.ScheduledAt.HasValue || reopening))
            current = RefTestSchedulePolicy.ResolveLegacy(attempt.CreatedAt, attempt.ScheduledAt,
                attempt.SendInvitationsAutomatically, validity);
        if (current is null || !reopening && !RefTestExpirationRules.IsPendingDue(
            attempt.CreatedAt, validity, now, attempt.ScheduledAt, attempt.StartBeforeUtc))
        {
            if (replacement is not null)
                throw new RefTestValidationException("A replacement window is only allowed after the start deadline.");
            return new RetakeWindow(current, null);
        }

        if (replacement is null)
            throw new RefTestExpiredException();
        return new RetakeWindow(current, RefTestSchedulePolicy.Resolve(replacement, now, validity, current.OpensAtUtc));
    }

    public void Apply(RefTest attempt, DateTime now)
    {
        if (Replacement is not null)
            attempt.ChangeSchedule(Original!, Replacement, now);
        else if (Original is not null && attempt.Schedule is null)
            attempt.ReplaceSchedule(Original);
    }

    public async Task<(InvitationIntent Intent, DateTime? Dispatch)?> PlanInvitationAsync(
        RefTest attempt, bool rotatesToken, FindRetakeInvitationAsync? findPending, CancellationToken cancellationToken)
    {
        // Previously delivered links need a replacement only when this command issued a new token.
        if (attempt.InvitationSentAt.HasValue)
            return rotatesToken ? (InvitationIntent.Manual, Replacement?.InvitationAtUtc) : null;

        var freezesLegacyWindow = Original is not null && !attempt.ScheduleRevision.HasValue;
        if (!rotatesToken && Replacement is null && !freezesLegacyWindow)
            return null;

        var pending = findPending is null ? null : await findPending(attempt, cancellationToken);
        var automatic = Replacement is null
            ? pending?.Intent == InvitationIntent.Automatic && attempt.SendInvitationsAutomatically
            : Replacement.Mode != InvitationMode.Disabled;
        if (pending?.Intent != InvitationIntent.Manual && !automatic)
            return null;

        if (!rotatesToken && string.IsNullOrEmpty(attempt.ProtectedInvitationToken))
            throw new RefTestValidationException("Select token regeneration to issue a new invitation.");
        return (pending?.Intent ?? InvitationIntent.Automatic,
            Replacement is null ? pending?.ExecuteAfter : Replacement.InvitationAtUtc);
    }
}

/// <summary>
/// Resets RefTests so they can be taken again. Each RefTest is saved on its own: a failure rolls
/// back only that RefTest's changes, including the jobs cancelled or staged for it.
/// </summary>
public sealed class ResetRefTestsHandler(IRefTestSubscriptionService subscriptionService, TimeProvider timeProvider,
    FeatureSelection features, RefTestExpirationConfiguration? expiration = null, ScoreConfiguration? defaults = null)
{
    public async Task<ResetRefTestsOutcome> HandleAsync(
        IReadOnlyList<Guid> ids,
        RefTestResetType resetType,
        bool regenerateToken,
        IRefTestUnitOfWork unitOfWork,
        CancellationToken cancellationToken,
        RefTestScheduleRequest? replacementSchedule = null,
        long? expectedVersion = null,
        bool canReschedule = false,
        FindRetakeInvitationAsync? findPending = null,
        Func<Guid, CancellationToken, Task<ScoringPolicy?>>? findSessionPolicy = null,
        string? reopeningFingerprint = null, bool acknowledgeReopening = false)
    {
        FeatureAccess.Require(features, resetType == RefTestResetType.Hard ? SettingId.FeatureHardReset : SettingId.FeatureSoftReset);
        if (ids.Count > 1) FeatureAccess.Require(features, SettingId.FeatureBulkActions);
        var refTests = (await unitOfWork.GetRefTestsAsync([.. ids], cancellationToken)).ToList();
        var reset = new List<ResetRefTest>();
        var failures = new List<RefTestItemFailure>();

        // A hard reset always issues a new token; a soft reset only when asked to.
        var willRegenerateToken = resetType == RefTestResetType.Hard || regenerateToken;
        if (replacementSchedule == null || canReschedule)
            await RetakeWindow.RequireAllowedAsync(features, refTests, replacementSchedule, willRegenerateToken,
                resetType == RefTestResetType.Soft && regenerateToken, findPending, cancellationToken);
        var validity = (expiration ?? new RefTestExpirationConfiguration()).ExpirationIfNotStarted;

        foreach (var id in ids)
        {
            RefTest? refTest = null;
            try
            {
                refTest = refTests.FirstOrDefault(rt => rt.Id == id) ?? throw new RefTestNotFoundException(id);
                if (!Enum.IsDefined(resetType))
                    throw new RefTestValidationException("Select a valid reset type.");
                refTest.EnsureCanReset();
                var session = await SessionReopening.CheckScopeAsync(unitOfWork, refTest, ids.Count,
                    reopeningFingerprint, acknowledgeReopening, cancellationToken);
                var now = timeProvider.GetUtcNow().UtcDateTime;
                var window = RetakeWindow.Prepare(refTest, now, validity, ids.Count,
                    replacementSchedule, expectedVersion, canReschedule, session?.PublicationClosedAtUtc != null);
                var invitation = await window.PlanInvitationAsync(refTest, willRegenerateToken, findPending, cancellationToken);
                // A legacy unscheduled soft reset keeps CreatedAt. Never replace a link with one
                // that has already expired, even when the unscheduled row has no stored cutoff.
                if (resetType == RefTestResetType.Soft && window.Original is null && willRegenerateToken
                    && RefTestExpirationRules.IsPendingDue(refTest.CreatedAt, validity, now))
                    throw new RefTestExpiredException();

                // Resolve before touching any outstanding jobs. The old result never acquires the
                // prospective rules, even if a later item in the batch fails.
                var adopt = refTest.ScoringPolicy is null
                    ? await ResolveLegacyPolicyAsync(refTest, now, findSessionPolicy, cancellationToken)
                    : null;

                await SessionReopening.ConfirmRetakeAsync(unitOfWork, session, refTest, resetType, regenerateToken,
                    replacementSchedule, reopeningFingerprint, acknowledgeReopening, now, cancellationToken);

                // Results are cleared by both kinds of reset, so result emails always go. Invitation
                // and expiration jobs only go when the token they carry is replaced.
                if (willRegenerateToken)
                    await unitOfWork.CancelPendingJobsAsync(id, cancellationToken);
                else
                    await unitOfWork.CancelPendingResultEmailsAsync(id, cancellationToken);

                var oldStatus = refTest.Status;

                if (resetType == RefTestResetType.Soft)
                    refTest.SoftReset(regenerateToken);
                else
                    refTest.HardReset(now);

                if (adopt is not null)
                    refTest.AdoptScoringPolicy(adopt);
                window.Apply(refTest, now);
                if (invitation is { } send)
                {
                    RefTestSchedulePolicy.EnsureCanInvite(refTest, now, validity);
                    await unitOfWork.StageInvitationEmailAsync(refTest, send.Dispatch, cancellationToken, send.Intent);
                }

                await unitOfWork.SaveChangesAsync(cancellationToken);
                reset.Add(new ResetRefTest(refTest, oldStatus));
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                if (refTest is not null)
                    await ReplaceWithPersistedAsync(refTests, refTest, unitOfWork, cancellationToken);
                failures.Add(new RefTestItemFailure(id, ex, refTest is { IsAnonymized: false, ScorePublishedAtUtc: not null }));
            }
        }

        foreach (var item in reset)
            await subscriptionService.PublishRefTestResetAsync(
                item.RefTest.Id, item.OldStatus, resetType, item.RefTest.Status, item.RefTest.CreatedAt,
                item.RefTest.InvitationSentAt.HasValue, cancellationToken);

        return new ResetRefTestsOutcome(reset, failures);
    }

    private async Task<ScoringPolicy> ResolveLegacyPolicyAsync(RefTest attempt, DateTime now,
        Func<Guid, CancellationToken, Task<ScoringPolicy?>>? findSessionPolicy, CancellationToken cancellationToken)
    {
        if (attempt.Status != RefTestStatus.Completed)
            throw new ScoringException(ScoringError.Invalid);
        if (attempt.ExamSessionEntryId is not { } entryId)
            return RefTestScoringPolicy.Confirm(defaults ?? throw new ScoringException(ScoringError.Invalid), now);

        // A linked legacy row must inherit the same prospective policy as a newly added entry.
        if (findSessionPolicy is null)
            throw new ScoringException(ScoringError.Invalid);
        return await findSessionPolicy(entryId, cancellationToken) ?? throw new ScoringException(ScoringError.Invalid);
    }

    /// <summary>Rolls back a failed item and swaps in its persisted state for any later duplicate id.</summary>
    internal static async Task ReplaceWithPersistedAsync(
        List<RefTest> refTests,
        RefTest refTest,
        IRefTestUnitOfWork unitOfWork,
        CancellationToken cancellationToken)
    {
        var restored = await unitOfWork.DiscardChangesAsync(refTest, cancellationToken);
        var index = refTests.IndexOf(refTest);
        if (index < 0)
            return;

        if (restored is null)
            refTests.RemoveAt(index);
        else
            refTests[index] = restored;
    }
}

/// <summary>
/// Revives expired RefTests to Pending with a new token and a valid start window. Each
/// RefTest is saved on its own, and a failure rolls back only that RefTest's changes.
/// </summary>
public sealed class ReviveRefTestsHandler(IRefTestSubscriptionService subscriptionService, TimeProvider timeProvider,
    FeatureSelection features, RefTestExpirationConfiguration? expiration = null)
{
    public async Task<ReviveRefTestsOutcome> HandleAsync(
        IReadOnlyList<Guid> ids,
        IRefTestUnitOfWork unitOfWork,
        CancellationToken cancellationToken,
        RefTestScheduleRequest? replacementSchedule = null,
        long? expectedVersion = null,
        bool canReschedule = false,
        FindRetakeInvitationAsync? findPending = null,
        string? reopeningFingerprint = null, bool acknowledgeReopening = false)
    {
        FeatureAccess.Require(features, SettingId.FeatureRevive);
        if (ids.Count > 1) FeatureAccess.Require(features, SettingId.FeatureBulkActions);
        var refTests = (await unitOfWork.GetRefTestsAsync([.. ids], cancellationToken)).ToList();
        if (replacementSchedule == null || canReschedule)
            await RetakeWindow.RequireAllowedAsync(features, refTests, replacementSchedule, true, false,
                findPending, cancellationToken);
        var revived = new List<RefTest>();
        var failures = new List<RefTestItemFailure>();
        var validity = (expiration ?? new RefTestExpirationConfiguration()).ExpirationIfNotStarted;

        foreach (var id in ids)
        {
            var refTest = refTests.FirstOrDefault(rt => rt.Id == id);
            try
            {
                if (refTest is null)
                    throw new RefTestNotFoundException(id);

                refTest.EnsureCanRevive();
                var session = await SessionReopening.CheckScopeAsync(unitOfWork, refTest, ids.Count,
                    reopeningFingerprint, acknowledgeReopening, cancellationToken);
                var now = timeProvider.GetUtcNow().UtcDateTime;
                var window = RetakeWindow.Prepare(refTest, now, validity, ids.Count,
                    replacementSchedule, expectedVersion, canReschedule, session?.PublicationClosedAtUtc != null);
                var invitation = await window.PlanInvitationAsync(refTest, true, findPending, cancellationToken);

                await SessionReopening.ConfirmRetakeAsync(unitOfWork, session, refTest, null, true,
                    replacementSchedule, reopeningFingerprint, acknowledgeReopening, now, cancellationToken);

                // Pending jobs carry the old token, old scores or an outdated expiry check.
                await unitOfWork.CancelPendingJobsAsync(id, cancellationToken);

                refTest.Revive(now);
                window.Apply(refTest, now);
                if (invitation is { } send)
                {
                    RefTestSchedulePolicy.EnsureCanInvite(refTest, now, validity);
                    await unitOfWork.StageInvitationEmailAsync(refTest, send.Dispatch, cancellationToken, send.Intent);
                }

                await unitOfWork.SaveChangesAsync(cancellationToken);
                revived.Add(refTest);
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
            {
                if (refTest is not null)
                    await ResetRefTestsHandler.ReplaceWithPersistedAsync(refTests, refTest, unitOfWork, cancellationToken);
                failures.Add(new RefTestItemFailure(id, ex));
            }
        }

        foreach (var refTest in revived)
            await subscriptionService.PublishRefTestRevivedAsync(
                refTest.Id, refTest.Status, refTest.CreatedAt, refTest.InvitationSentAt.HasValue, cancellationToken);

        return new ReviveRefTestsOutcome(revived, failures);
    }
}
