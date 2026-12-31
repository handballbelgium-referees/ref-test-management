using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.ExamSessions;

/// <summary>A scan is only a wake-up hint. Time, cycle and membership are rechecked on every attempt.</summary>
public sealed class CloseExamSessionHandler(Func<IPublicationUnitOfWork> open, EmailConfiguration email,
    TimeProvider clock, RefTestExpirationConfiguration expiration, ISettingsReader? settings = null)
{
    public async Task<bool> HandleAsync(Guid id, long expectedCycle, CancellationToken ct)
    {
        for (var retry = 0; ; retry++)
        {
            ct.ThrowIfCancellationRequested();
            await using var work = open();
            var target = await work.LoadAsync(id, true, ct);
            if (target?.Session is not { } session || session.PublicationClosedAtUtc.HasValue ||
                session.PublicationCycle != expectedCycle)
                return false;

            var now = clock.GetUtcNow().UtcDateTime;
            var validity = expiration.ExpirationIfNotStarted;
            var defaultDeadline = session.Settings.Schedule?.StartBeforeUtc ??
                RefTestWindow.From(session.CreatedAtUtc, session.Settings.ScheduledAt, null, null, validity).StartBeforeUtc;
            var window = SessionPublicationWindow.Calculate(defaultDeadline, target.Attempts.Select(t =>
                new SessionPublicationAttempt(RefTestWindow.From(t, validity).StartBeforeUtc, t.Status)));
            var closing = window.CanCloseAt(now);
            if (!closing)
            {
                // In-progress includes any extension, grace period and pending timeout grading.
                var next = now < window.LatestStartBeforeUtc ? window.LatestStartBeforeUtc : now.AddMinutes(1);
                if (session.NextPublicationCheckUtc == next)
                    return false;
                session.DeferPublicationCheck(next);
            }
            else
            {
                var delay = settings == null ? email.ScheduledDelayMinutes : (await settings.ReadAsync(ct)).Values.DelayMinutes;
                work.RecordClose(session.ClosePublication(window, now));
                foreach (var attempt in target.Attempts.Where(t => t.Status == RefTestStatus.Completed))
                {
                    var decision = await ApplyPublication.ApplyWithDelayAsync(attempt, session, PublicationAction.Automatic,
                        now, delay, work.RefTests, ct);
                    if (decision.Block is PublicationBlock.InvalidState or PublicationBlock.Inactive)
                        throw new InvalidOperationException("Inconsistent completion at session close.");
                }
            }

            try
            {
                await work.CommitAsync(ct);
                return closing;
            }
            catch (PublicationConflictException) when (retry < 2)
            {
                // Disposing this context also discards its uncommitted audit events.
            }
        }
    }
}
