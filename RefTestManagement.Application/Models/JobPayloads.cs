namespace Handball.Belgium.RefTestManagement.Application.Models;

using System.Globalization;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

/// <summary>
/// Base interface for job payloads
/// </summary>
public interface IJobPayload
{
}

public enum InvitationIntent
{
    Automatic,
    Manual
}

/// <summary>
/// Bind queued work to an attempt, credential and schedule. Resolve the recipient and the
/// message from the current attempt at dispatch, even for older jobs containing those fields.
/// </summary>
public sealed record InvitationEmailPayload(
    Guid RefTestId, string TokenHash, long? ScheduleRevision = null, InvitationIntent? Intent = null) : IJobPayload;

/// <summary>Effective times shared by invitations, approval messages and personal-data exports.</summary>
public sealed record RefTestWindow(DateTime OpensAtUtc, DateTime StartBeforeUtc, string TimeZoneId)
{
    // Before independent invitation dates, the opening doubled as the planned dispatch.
    // With automation off there is no planned dispatch to delay an explicit request.
    public static DateTime? PlannedInvitationAt(RefTest attempt) =>
        attempt.ScheduleRevision.HasValue ? attempt.InvitationAtUtc
            : attempt.SendInvitationsAutomatically ? attempt.ScheduledAt : null;

    public static RefTestWindow From(RefTest attempt, TimeSpan defaultValidity) =>
        From(attempt.CreatedAt, attempt.ScheduledAt, attempt.StartBeforeUtc, attempt.ScheduleTimeZoneId, defaultValidity);

    public static RefTestWindow From(DateTime createdAt, DateTime? scheduledAt, DateTime? startBeforeUtc,
        string? timeZoneId, TimeSpan defaultValidity)
    {
        var opening = scheduledAt ?? createdAt;
        // Existing rows without a stored cutoff can have a later approval anchor.
        var cutoff = startBeforeUtc ?? (opening > createdAt ? opening : createdAt).Add(defaultValidity);
        return new RefTestWindow(DateTime.SpecifyKind(opening, DateTimeKind.Utc),
            DateTime.SpecifyKind(cutoff, DateTimeKind.Utc), timeZoneId ?? "UTC");
    }

    public string Format(DateTime utc, string language)
    {
        var zone = TimeZoneInfo.FindSystemTimeZoneById(TimeZoneId);
        var local = TimeZoneInfo.ConvertTime(new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)), zone);
        return $"{local.ToString("G", CultureInfo.GetCultureInfo(language))} {TimeZoneId} (UTC{local:zzz})";
    }
}

/// <summary>
/// Bind a delivery to the saved completion. Resolve the current recipient, rules and answers
/// only after the worker checks eligibility. Old, unversioned jobs lack a completion binding.
/// </summary>
public sealed record ResultEmailPayload(
    Guid RefTestId, int Version, Guid? CompletionId, DateTime CompletedAt,
    int QuestionScore, int AnswerScore, int TotalQuestions, int AnswerTotal, double Percentage) : IJobPayload;

/// <summary>
/// Payload for report email jobs
/// </summary>
public record ReportEmailPayload(
    string[] RecipientEmails,
    List<RefTestReportPayloadData> RefTests,
    string Timestamp,
    int Version = 0
) : IJobPayload;

/// <summary>
/// RefTest data for report email payload
/// </summary>
public record RefTestReportPayloadData(
    Guid RefTestId,
    string TitleName,
    string FirstName,
    string LastName,
    DateTime? StartedAt,
    DateTime? CompletedAt,
    int? QuestionScore,
    int QuestionTotal,
    int? AnswerScore,
    int? AnswerTotal,
    double? Percentage,
    bool? Passed,
    string? Language,
    TimeSpan? Duration,
    ScoringPolicy? ScoringPolicy = null,
    Guid? CompletionId = null,
    RefTestStatus? Status = null
);

/// <summary>
/// Payload for RefTest expiration check jobs
/// </summary>
public record RefTestExpirationPayload(
    Guid RefTestId,
    RefTestExpirationAction Action
) : IJobPayload;

/// <summary>
/// Payload for approval notification emails sent to approvers when RefTests are awaiting review
/// </summary>
public record ApprovalNotificationEmailPayload(
    string CreatorName,
    string CreatorEmail,
    string? TitleValue,
    List<ApprovalNotificationRefTestItem> RefTests
) : IJobPayload;

/// <summary>
/// Per-RefTest entry in an approval notification email
/// </summary>
public record ApprovalNotificationRefTestItem(
    Guid Id,
    string FirstName,
    string LastName,
    string Email,
    DateTime? ScheduledAt
);

/// <summary>
/// Payload for approval-decision confirmation emails sent to the creator when their RefTests are approved or rejected
/// </summary>
public record ApprovalDecisionEmailPayload(
    string CreatorName,
    string CreatorEmail,
    string ApproverName,
    bool IsApproved,
    string? RejectionReason,
    string? TitleValue,
    List<ApprovalNotificationRefTestItem> RefTests
) : IJobPayload
{
    /// <summary>
    /// Clears the shared rejection text when this decision email includes the RefTest being
    /// erased. A decision email can group several RefTests for the same creator.
    /// </summary>
    /// <param name="refTestId">The erased RefTest's identifier.</param>
    public ApprovalDecisionEmailPayload RedactRejectionReasonFor(Guid refTestId)
    {
        if (RejectionReason is null
            || RefTests is null
            || !RefTests.Any(refTest => refTest.Id == refTestId))
            return this;

        return this with { RejectionReason = null };
    }
}

/// <summary>
/// Action to take for an expired RefTest
/// </summary>
public enum RefTestExpirationAction
{
    /// <summary>
    /// Mark the RefTest as expired (for pending tests)
    /// </summary>
    MarkAsExpired,
    
    /// <summary>
    /// Auto-complete the RefTest (for in-progress tests)
    /// </summary>
    AutoComplete
}
