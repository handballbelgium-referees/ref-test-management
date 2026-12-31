namespace Handball.Belgium.RefTestManagement.Application.Models;

using System.Globalization;
using Handball.Belgium.RefTestManagement.Application.Settings;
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

    public string Format(DateTime utc, string language) =>
        BrusselsTime.Format(utc, CultureInfo.GetCultureInfo(language));
}

/// <summary>
/// Bind a delivery to the saved completion. Resolve the current recipient, rules and answers
/// only after the worker checks eligibility. Old, unversioned jobs lack a completion binding.
/// </summary>
public sealed record ResultEmailPayload(
    Guid RefTestId, int Version, Guid? CompletionId, DateTime CompletedAt,
    int QuestionScore, int AnswerScore, int TotalQuestions, int AnswerTotal, double Percentage,
    Guid? IntentId = null, PublicationContent? Content = null) : IJobPayload
{
    /// <summary>A pending scheduling decision. Only a separate, intent-bound v2 job may dispatch.</summary>
    public static ResultEmailPayload Plan(Guid attemptId, Guid completionKey, PublicationContent content)
    {
        ArgumentOutOfRangeException.ThrowIfEqual(attemptId, Guid.Empty);
        ArgumentOutOfRangeException.ThrowIfEqual(completionKey, Guid.Empty);
        if (content is not (PublicationContent.Score or PublicationContent.FullReview))
            throw new ArgumentOutOfRangeException(nameof(content));
        return new(attemptId, 3, completionKey, default, 0, 0, 0, 0, 0, Content: content);
    }
}

[Flags]
public enum ReportFormats
{
    None = 0,
    Pdf = 1,
    Excel = 2,
    Both = Pdf | Excel
}

/// <summary>
/// Version 2 binds a reviewed report to its admitted formats and settings revision.
/// Older payloads have neither field and cannot establish admission after a pause.
/// </summary>
public record ReportEmailPayload(
    string[] RecipientEmails,
    List<RefTestReportPayloadData> RefTests,
    string Timestamp,
    int Version = 0,
    long? SettingsRevision = null,
    ReportFormats? Formats = null
) : IJobPayload
{
    public static ReportFormats EnabledFormats(FeatureSelection selection) =>
        (selection.Available(SettingId.FeatureReportPdf) ? ReportFormats.Pdf : ReportFormats.None) |
        (selection.Available(SettingId.FeatureReportExcel) ? ReportFormats.Excel : ReportFormats.None);
}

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
