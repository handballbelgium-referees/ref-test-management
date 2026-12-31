using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using static Handball.Belgium.RefTestManagement.Application.Settings.SettingId;

namespace Handball.Belgium.RefTestManagement.Application.RefTests;

/// <summary>Trusted checks for updates that can also issue or replace an invitation.</summary>
public sealed record InvitationUpdatePolicy(
    TimeProvider Clock,
    TimeSpan DefaultValidity,
    Func<Task<bool>> CanSend,
    Func<RefTest, CancellationToken, Task<(InvitationIntent Intent, DateTime ExecuteAfter)?>> PendingInvitation)
{
    internal async Task EnsureEligibleAsync(RefTest attempt, bool willSend, Func<Task> checkFeatures)
    {
        if (willSend && !await CanSend())
            throw new UnauthorizedAccessException();

        // Check the deadline after both live lookups, before changing the credential.
        await checkFeatures();
        RefTestSchedulePolicy.EnsureCanInvite(attempt, Clock.GetUtcNow().UtcDateTime, DefaultValidity);
    }
}

/// <summary>
/// Single-RefTest updates. Each use case loads the RefTest, applies the domain change, stages any
/// email the change makes due and saves once, so the email can never be lost or sent for a change
/// that was not persisted. A missing RefTest throws <see cref="RefTestNotFoundException"/>.
/// </summary>
public static class RefTestUpdateHandler
{
    /// <summary>
    /// Updates name and email. A changed email clears pending data-export requests for the old
    /// address and, when asked and an invitation was already sent, re-invites with a new token.
    /// </summary>
    public static async Task<RefTest> UpdateDetailsAsync(
        Guid id, string firstName, string lastName, string email, bool resendInvitation,
        IRefTestUnitOfWork unitOfWork, CancellationToken cancellationToken,
        InvitationUpdatePolicy? invitation = null, FeatureAccess? features = null)
    {
        var refTest = await LoadAsync(id, unitOfWork, cancellationToken);
        // A staff edit must not substitute a different participant for a confirmed roster place.
        if (refTest.ExamSessionEntryId.HasValue)
            throw new InvalidRefTestStatusException("Participant details are fixed for an exam session.");

        var previousEmail = refTest.Email;
        var emailChanged = previousEmail != email;
        var willSend = emailChanged && resendInvitation && refTest.InvitationSentAt.HasValue;
        if (willSend)
            await (invitation ?? throw new UnauthorizedAccessException()).EnsureEligibleAsync(refTest, true,
                async () => FeatureAccess.Require(await ReadFeaturesAsync(features, cancellationToken),
                    FeatureRequestInvitations, FeatureDispatchInvitations));

        return await SaveUpdateAsync(refTest, unitOfWork, cancellationToken, async () =>
        {
            refTest.UpdateBasicDetails(firstName, lastName, email);

            if (emailChanged)
                await unitOfWork.ClearPersonalDataExportRequestsAsync(previousEmail, cancellationToken);

            if (willSend)
            {
                // Clearing earlier export requests can cross the deadline.
                RefTestSchedulePolicy.EnsureCanInvite(refTest, invitation!.Clock.GetUtcNow().UtcDateTime, invitation.DefaultValidity);
                refTest.RegenerateToken();
                await unitOfWork.StageInvitationEmailAsync(refTest, RefTestWindow.PlannedInvitationAt(refTest),
                    cancellationToken, InvitationIntent.Manual);
            }
        });
    }

    /// <summary>
    /// Updates title, question count, time limit and questions. Specific question numbers win over
    /// random questions; with neither, the current questions are kept.
    /// </summary>
    public static async Task<RefTest> UpdateConfigurationAsync(
        Guid id, Guid titleId, int numberOfQuestions, int maxTimeInMinutes,
        IReadOnlyList<string>? specificQuestionNumbers, bool randomQuestions, IIhfRulesQuestionsService questionsService,
        IRefTestUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        var refTest = await LoadAsync(id, unitOfWork, cancellationToken);

        IReadOnlyList<string> questionIds;
        if (specificQuestionNumbers is not null)
            questionIds = await questionsService.GetQuestionIdsByNumberAsync([.. specificQuestionNumbers], cancellationToken);
        else if (randomQuestions)
            questionIds = await questionsService.GetRandomQuestionIdsAsync(numberOfQuestions, cancellationToken);
        else
            questionIds = refTest.QuestionIds;

        refTest.UpdateTestConfiguration(titleId, numberOfQuestions, maxTimeInMinutes, questionIds);
        await unitOfWork.SaveChangesAsync(cancellationToken);
        return refTest;
    }

    /// <summary>Gives an in-progress participant more time and tells connected clients.</summary>
    public static async Task<RefTest> ExtendTimeAsync(
        Guid id, int additionalMinutes, IRefTestSubscriptionService subscriptionService, TimeProvider timeProvider,
        IRefTestUnitOfWork unitOfWork, CancellationToken cancellationToken)
    {
        var refTest = await LoadAsync(id, unitOfWork, cancellationToken);

        refTest.ExtendTime(additionalMinutes);
        await unitOfWork.SaveChangesAsync(cancellationToken);

        await subscriptionService.PublishTimeExtendedAsync(
            refTest.Id, refTest.MaxTimeInMinutes, additionalMinutes, timeProvider.GetUtcNow().UtcDateTime,
            cancellationToken);
        return refTest;
    }

    /// <summary>
    /// Updates the automatic-email settings. Switching one on sends what is now due: the invitation
    /// for a pending RefTest that never got one, or the results for a completed RefTest that never
    /// got them.
    /// </summary>
    public static async Task<RefTest> UpdateNotificationSettingsAsync(
        Guid id, bool? sendInvitationsAutomatically, bool? sendResultsAutomatically,
        IRefTestUnitOfWork unitOfWork, CancellationToken cancellationToken,
        InvitationUpdatePolicy? invitation = null, FeatureAccess? features = null)
    {
        var refTest = await LoadAsync(id, unitOfWork, cancellationToken);
        var invitationsWereAutomatic = refTest.SendInvitationsAutomatically;
        var resultsWereAutomatic = refTest.SendResultsAutomatically;
        var invitationWasSent = refTest.InvitationSentAt.HasValue;

        var changingInvitations = sendInvitationsAutomatically.HasValue
            && sendInvitationsAutomatically != invitationsWereAutomatic && !invitationWasSent;
        async Task CheckEnrollmentAsync()
        {
            // Compare against stored choices. An unchanged value submitted by an old form or an
            // opt-out never creates an enrollment, even during a settings outage.
            var enrollInvitations = changingInvitations && sendInvitationsAutomatically == true;
            var enrollResults = !resultsWereAutomatic && sendResultsAutomatically == true;
            if (!enrollInvitations && !enrollResults) return;
            var selection = await ReadFeaturesAsync(features, cancellationToken);
            FeatureAccess.Require(selection, FeatureChangeNotifications);
            if (enrollInvitations) FeatureAccess.Require(selection, FeatureNewAutoInvitations);
            if (enrollResults) FeatureAccess.Require(selection, FeatureNewAutoResults);
        }

        (InvitationIntent Intent, DateTime ExecuteAfter)? pending = null;
        if (changingInvitations)
        {
            if (invitation is null)
                throw new UnauthorizedAccessException();
            pending = await invitation.PendingInvitation(refTest, cancellationToken);
            // Legacy attempts have no revision to invalidate a pending manual job. Its
            // existing authorization and dispatch still apply without a second send.
            var willSend = pending?.Intent == InvitationIntent.Manual
                ? refTest.ScheduleRevision.HasValue : sendInvitationsAutomatically == true;
            await invitation.EnsureEligibleAsync(refTest, willSend, CheckEnrollmentAsync);
        }
        else
            await CheckEnrollmentAsync();

        return await SaveUpdateAsync(refTest, unitOfWork, cancellationToken, async () =>
        {
            refTest.UpdateNotificationSettings(sendInvitationsAutomatically, sendResultsAutomatically);

            // A stored window changes revision when the toggle changes. Carry an explicit
            // request forward with its original dispatch time, even when automatic mail stops.
            if (pending?.Intent == InvitationIntent.Manual)
            {
                if (refTest.ScheduleRevision.HasValue)
                    await unitOfWork.StageInvitationEmailAsync(refTest, pending.Value.ExecuteAfter, cancellationToken,
                        InvitationIntent.Manual);
            }
            else if (changingInvitations && sendInvitationsAutomatically == true)
            {
                refTest.RegenerateToken();
                await unitOfWork.StageInvitationEmailAsync(refTest, RefTestWindow.PlannedInvitationAt(refTest), cancellationToken);
            }

            if (refTest.SendResultsAutomatically && !resultsWereAutomatic
                && refTest.Status == RefTestStatus.Completed)
            {
                await ResultDeliveryPolicy.StageAsync(refTest, unitOfWork,
                    (invitation?.Clock ?? TimeProvider.System).GetUtcNow().UtcDateTime, null, cancellationToken);
            }
        });
    }

    /// <summary>
    /// Issues a new token. A participant who already had an invitation gets a new one in the same
    /// save: a rotated token that never reaches them locks them out of the test.
    /// </summary>
    public static async Task<RefTest> RegenerateTokenAsync(
        Guid id, IRefTestUnitOfWork unitOfWork, CancellationToken cancellationToken,
        InvitationUpdatePolicy? invitation = null, FeatureAccess? features = null)
    {
        var refTest = await LoadAsync(id, unitOfWork, cancellationToken);
        if (invitation is null)
            throw new UnauthorizedAccessException();
        var pending = await invitation.PendingInvitation(refTest, cancellationToken);
        var intent = refTest.InvitationSentAt.HasValue ? InvitationIntent.Manual : pending?.Intent;
        await invitation.EnsureEligibleAsync(refTest, intent.HasValue, async () =>
        {
            var selection = await ReadFeaturesAsync(features, cancellationToken);
            FeatureAccess.Require(selection, FeatureRotateLink);
            // A delivered credential needs a new request. An unsent request already has its
            // own admission, but neither binding may be replaced while dispatch is paused.
            if (refTest.InvitationSentAt.HasValue) FeatureAccess.Require(selection, FeatureRequestInvitations);
            if (intent.HasValue) FeatureAccess.Require(selection, FeatureDispatchInvitations);
        });

        return await SaveUpdateAsync(refTest, unitOfWork, cancellationToken, async () =>
        {
            refTest.RegenerateToken();
            if (intent.HasValue)
                await unitOfWork.StageInvitationEmailAsync(refTest, pending?.ExecuteAfter ?? RefTestWindow.PlannedInvitationAt(refTest),
                    cancellationToken, intent.Value);
        });
    }

    private static async Task<FeatureSelection> ReadFeaturesAsync(FeatureAccess? access, CancellationToken ct)
    {
        if (access is null) throw new SettingsValidationException(FeatureAccess.Unavailable);
        return (await access.ReadAsync(ct)).Values.Features;
    }

    private static async Task<RefTest> SaveUpdateAsync(RefTest attempt, IRefTestUnitOfWork work,
        CancellationToken cancellationToken, Func<Task> apply)
    {
        try
        {
            await apply();
            await work.SaveChangesAsync(cancellationToken);
            return attempt;
        }
        catch
        {
            // Staging or committing may have failed after changing a token, export request
            // or outbox row. A later mutation on this context must not save any of them.
            await work.DiscardChangesAsync(attempt, CancellationToken.None);
            throw;
        }
    }

    private static async Task<RefTest> LoadAsync(Guid id, IRefTestUnitOfWork unitOfWork, CancellationToken cancellationToken) =>
        (await unitOfWork.GetRefTestsAsync([id], cancellationToken)).SingleOrDefault()
        ?? throw new RefTestNotFoundException(id);
}
