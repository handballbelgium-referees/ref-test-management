using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.RefTests;

/// <summary>
/// Apply one authorized transition to a tracked attempt. For a sitting the caller loads its guard
/// before selecting active members. The caller commits the whole operation, including the guard.
/// </summary>
public static class ApplyPublication
{
    public static async Task<PublicationDecision> ApplyAsync(RefTest attempt, ExamSession? session,
        PublicationAction action, DateTime nowUtc, EmailConfiguration email, IRefTestUnitOfWork work, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var current = attempt.PublicationState;
        if (attempt.ExamSessionEntryId.HasValue != (session is not null) ||
            session is { Settings.PublicationPolicy: null } || session?.PublicationClosedAtUtc > nowUtc)
            return new(current, false, false, PublicationBlock.InvalidState);

        var decision = PublicationDecision.Evaluate(attempt.PublicationPolicy, current,
            attempt.PublicationKey ?? Guid.Empty, attempt.Status == RefTestStatus.Completed && !attempt.IsAnonymized,
            session?.PublicationCycle, session?.PublicationClosedAtUtc is not null, action, nowUtc);
        if (!decision.Changed)
            return decision;

        attempt.ApplyPublication(decision.State!);
        if (decision.ReviewReleased)
            session?.MarkAnswerKeyExposed();

        // An ambiguous historical send stays with staff for reconciliation.
        if (!attempt.SendResultsAutomatically || attempt.PublicationNeedsReview)
            return decision;

        var due = nowUtc.AddMinutes(email.ScheduledDelayMinutes);
        var key = decision.State!.CompletionKey;
        if (decision.ReviewReleased && current?.Score is not null)
        {
            var deliveries = await work.GetResultDeliveriesAsync(key, ct);
            due = ResultDeliveryPolicy.Combine(deliveries, due, nowUtc, nowUtc);
        }

        await work.StageResultDeliveryAsync(new ResultDeliveryIntent(attempt.Id, key, decision.Notification, nowUtc, due), ct);
        return decision;
    }
}
