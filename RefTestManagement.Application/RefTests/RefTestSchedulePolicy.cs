using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Application.Models;

namespace Handball.Belgium.RefTestManagement.Application.RefTests;

/// <summary>Organizer choices before confirmation. An omitted opening means open immediately.</summary>
public sealed record RefTestScheduleRequest(
    InvitationMode Mode,
    string TimeZoneId,
    DateTimeOffset? OpensAt = null,
    DateTimeOffset? InvitationAt = null,
    DateTimeOffset? StartBefore = null,
    TimeSpan? Validity = null);

/// <summary>Another write or an active delivery prevents this change from being applied safely.</summary>
public sealed class RefTestScheduleConflictException() : Exception("The RefTest schedule has changed.");

/// <summary>Resolve the schedule once, independently of the server's local time zone.</summary>
public static class RefTestSchedulePolicy
{
    /// <summary>An elapsed pending window can be reopened. An expired record needs explicit revival.</summary>
    public static bool IsEligible(RefTestStatus status) =>
        status is RefTestStatus.Pending or RefTestStatus.PendingApproval or RefTestStatus.Rejected;

    public static RefTestSchedule Effective(RefTest attempt, TimeSpan defaultValidity) =>
        attempt.Schedule ?? ResolveLegacy(attempt.CreatedAt, attempt.ScheduledAt,
            attempt.SendInvitationsAutomatically, defaultValidity);

    public static RefTestSchedule Effective(ExamSession session, TimeSpan defaultValidity) =>
        session.Settings.Schedule ?? ResolveLegacy(session.CreatedAtUtc, session.Settings.ScheduledAt,
            session.Settings.SendAutomatedInvitations, defaultValidity);

    public static LegacySchedule Legacy(DateTime createdAt, DateTime? scheduledAt, bool automatic, TimeSpan validity)
    {
        var window = RefTestWindow.From(createdAt, scheduledAt, null, null, validity);
        var mode = !automatic ? InvitationMode.Disabled
            : scheduledAt.HasValue ? InvitationMode.AtOpening : InvitationMode.AsSoonAsEligible;
        return new(mode, window.OpensAtUtc, window.StartBeforeUtc);
    }

    /// <summary>Round only an exact match to the historical instant, never a new backdated input.</summary>
    public static RefTestSchedule ResolveEdit(RefTestScheduleRequest request, DateTime now, TimeSpan validity,
        RefTestSchedule current, LegacySchedule? legacy)
    {
        if (legacy != null && request.OpensAt is { } opening && opening.UtcDateTime == legacy.OpensAtUtc
            && legacy.OpensAtUtc != current.OpensAtUtc)
        {
            if (string.IsNullOrWhiteSpace(request.TimeZoneId) ||
                !TimeZoneInfo.TryFindSystemTimeZoneById(request.TimeZoneId, out var zone))
                throw new RefTestValidationException("Choose a valid time zone.");
            ToUtc(opening, zone);
            request = request with { OpensAt = TimeZoneInfo.ConvertTime(new DateTimeOffset(current.OpensAtUtc), zone) };
        }
        return Resolve(request, now, validity, current.OpensAtUtc);
    }

    /// <summary>Convert a legacy creation input or resolve the new choices once for the whole batch.</summary>
    public static RefTestSchedule ResolveCreation(
        RefTestScheduleRequest? request, DateTime? scheduledAt, bool automatic, DateTime nowUtc, TimeSpan defaultValidity)
    {
        if (request is not null)
        {
            if (scheduledAt.HasValue || automatic != (request.Mode != InvitationMode.Disabled))
                throw new RefTestValidationException("Check the schedule and automatic invitation settings.");
        }
        else
        {
            var mode = !automatic ? InvitationMode.Disabled
                : scheduledAt.HasValue ? InvitationMode.AtOpening : InvitationMode.AsSoonAsEligible;
            request = new RefTestScheduleRequest(mode, "UTC",
                scheduledAt is { } opening ? new DateTimeOffset(LegacyInstant(opening)) : null);
        }

        return Resolve(request, nowUtc, defaultValidity);
    }

    /// <summary>Freeze a legacy window before approval, reset or the creation of a later session entry.</summary>
    public static RefTestSchedule ResolveLegacy(
        DateTime createdAt, DateTime? scheduledAt, bool automatic, TimeSpan defaultValidity)
    {
        var opening = LegacyInstant(scheduledAt ?? createdAt);
        var created = LegacyInstant(createdAt);
        var anchor = opening > created ? opening : created;
        if (defaultValidity <= TimeSpan.Zero || defaultValidity > DateTime.MaxValue - anchor)
            throw new RefTestValidationException("The legacy window cannot be represented.");

        var mode = !automatic ? InvitationMode.Disabled
            : scheduledAt.HasValue ? InvitationMode.AtOpening : InvitationMode.AsSoonAsEligible;
        return new RefTestSchedule(mode, mode == InvitationMode.AtOpening ? opening : null,
            opening, anchor.Add(defaultValidity), "UTC");
    }

    /// <summary>Legacy values can predate whole-second storage. Never move a chosen opening earlier.</summary>
    private static DateTime LegacyInstant(DateTime value)
    {
        var utc = DateTime.SpecifyKind(value, DateTimeKind.Utc);
        var remainder = utc.Ticks % TimeSpan.TicksPerSecond;
        if (remainder == 0)
            return utc;
        var adjustment = TimeSpan.TicksPerSecond - remainder;
        if (adjustment > DateTime.MaxValue.Ticks - utc.Ticks)
            throw new RefTestValidationException("The legacy instant cannot be represented.");
        return utc.AddTicks(adjustment);
    }

    /// <summary>Check before issuing a new credential or making changes that require an invitation.</summary>
    public static void EnsureCanInvite(RefTest attempt, DateTime nowUtc, TimeSpan defaultValidity)
    {
        if (attempt.IsAnonymized || attempt.Status != RefTestStatus.Pending)
            throw new InvalidRefTestStatusException("Only an approved pending RefTest can be invited.");
        if (attempt.IsExpired(defaultValidity, nowUtc))
            throw new RefTestExpiredException();
    }

    /// <summary>Approval resets CreatedAt. Preserve a scheduled attempt's original cutoff first.</summary>
    public static void PrepareApproval(RefTest attempt, DateTime nowUtc, TimeSpan defaultValidity)
    {
        if (attempt.IsAnonymized || attempt.Status is not (RefTestStatus.PendingApproval or RefTestStatus.Rejected))
            throw new InvalidRefTestStatusException("Only an outstanding or rejected RefTest can be approved.");
        // A legacy standalone approval starts a fresh interval. A linked attempt must respect
        // the sitting's original window even if the close sweep has not yet run.
        if (!attempt.ExamSessionEntryId.HasValue && !attempt.StartBeforeUtc.HasValue && !attempt.ScheduledAt.HasValue)
            return;

        if (RefTestExpirationRules.IsPendingDue(attempt.CreatedAt, defaultValidity, nowUtc,
                attempt.ScheduledAt, attempt.StartBeforeUtc))
            throw new RefTestExpiredException();
        if (!attempt.StartBeforeUtc.HasValue)
            attempt.ReplaceSchedule(ResolveLegacy(attempt.CreatedAt, attempt.ScheduledAt,
                attempt.SendInvitationsAutomatically, defaultValidity));
    }

    /// <summary>
    /// A new schedule may inherit the configured validity. On edit, supply the stored opening
    /// so an elapsed opening can be retained without permitting a newly backdated one.
    /// </summary>
    public static RefTestSchedule Resolve(
        RefTestScheduleRequest request,
        DateTime nowUtc,
        TimeSpan defaultValidity,
        DateTime? currentOpeningUtc = null)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (nowUtc.Kind != DateTimeKind.Utc || currentOpeningUtc is { Kind: not DateTimeKind.Utc })
            throw new ArgumentException("Schedule evaluation requires UTC timestamps.");

        if (string.IsNullOrWhiteSpace(request.TimeZoneId)
            || request.TimeZoneId.Length > RefTestSchedule.MaxTimeZoneIdLength
            || !TimeZoneInfo.TryFindSystemTimeZoneById(request.TimeZoneId, out var zone)
            || (!zone.HasIanaId && request.TimeZoneId != "UTC"))
            throw new RefTestValidationException("Choose a valid IANA time zone or UTC.");

        var now = nowUtc.AddTicks(-(nowUtc.Ticks % TimeSpan.TicksPerSecond));
        var opening = request.OpensAt is { } starts ? ToUtc(starts, zone) : now;
        if (opening < now && opening != currentOpeningUtc)
            throw new RefTestValidationException("A new opening cannot be in the past.");

        DateTime? invitation = (request.Mode, request.InvitationAt) switch
        {
            (InvitationMode.Disabled or InvitationMode.AsSoonAsEligible, null) => null,
            (InvitationMode.AtOpening, null) => opening,
            (InvitationMode.Scheduled, { } dispatch) => ToUtc(dispatch, zone),
            _ => throw new RefTestValidationException("The invitation time must match the invitation mode.")
        };

        DateTime cutoff;
        long? validitySeconds = null;
        if (request.StartBefore is { } deadline)
        {
            if (request.Validity.HasValue)
                throw new RefTestValidationException("Choose either a fixed deadline or a validity interval.");
            cutoff = ToUtc(deadline, zone);
        }
        else
        {
            if (currentOpeningUtc.HasValue && !request.Validity.HasValue)
                throw new RefTestValidationException("Specify the deadline or validity when editing a schedule.");

            var validity = request.Validity ?? defaultValidity;
            if (validity <= TimeSpan.Zero || validity > DateTime.MaxValue - opening
                || validity.Ticks % TimeSpan.TicksPerSecond != 0)
                throw new RefTestValidationException("Choose a positive whole-second interval within range.");

            // Elapsed validity remains the same length across both daylight-saving transitions.
            validitySeconds = validity.Ticks / TimeSpan.TicksPerSecond;
            cutoff = opening.Add(validity);
        }

        if (cutoff <= now)
            throw new RefTestValidationException("The last-start deadline must be in the future.");

        return new RefTestSchedule(request.Mode, invitation, opening, cutoff, zone.Id, validitySeconds);
    }

    private static DateTime ToUtc(DateTimeOffset value, TimeZoneInfo zone)
    {
        // Check the offset at the proposed instant. Neither offset can describe a skipped
        // wall time, while either valid offset selects one occurrence of a repeated hour.
        if (zone.GetUtcOffset(value) != value.Offset)
            throw new RefTestValidationException("The time or offset does not exist in the selected time zone.");
        return value.UtcDateTime;
    }
}
