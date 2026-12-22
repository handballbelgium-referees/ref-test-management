namespace Handball.Belgium.RefTestManagement.Application.Models;

/// <summary>
/// Base interface for job payloads
/// </summary>
public interface IJobPayload
{
}

public enum DeliveryOrigin { Legacy, Automatic, Manual }

public sealed record InvitationIntent(DateTime Due, DeliveryOrigin Origin);

/// <summary>
/// Payload for invitation email jobs
/// </summary>
public record InvitationEmailPayload(
    Guid RefTestId,
    string Name,
    string Email,
    string TokenHash,
    int NumberOfQuestions,
    int MaxTimeInMinutes,
    DeliveryOrigin Origin = DeliveryOrigin.Legacy
) : IJobPayload;

/// <summary>
/// Payload for result email jobs
/// </summary>
public record ResultEmailPayload(
    Guid RefTestId,
    string Name,
    string Email,
    int QuestionScore,
    int AnswerScore,
    int TotalQuestions,
    int AnswerTotal,
    double Percentage,
    List<string> SelectedAnswerIds,
    List<string> WrongQuestionIds,
    List<string> WrongAnswerIds,
    DeliveryOrigin Origin = DeliveryOrigin.Legacy,
    DateTime? Completion = null,
    DateTime? PreviousAcceptance = null
) : IJobPayload
{
    // Providers differ in timestamp precision. Compare at the persisted millisecond.
    public bool MatchesCompletion(DateTime? current) => Completion.HasValue && SameInstant(Completion, current);

    public bool MatchesPriorDelivery(DateTime? current) => SameInstant(PreviousAcceptance, current);

    private static bool SameInstant(DateTime? left, DateTime? right) =>
        left?.Ticks / TimeSpan.TicksPerMillisecond == right?.Ticks / TimeSpan.TicksPerMillisecond;
}

/// <summary>
/// Payload for report email jobs
/// </summary>
public record ReportEmailPayload(
    string[] RecipientEmails,
    List<RefTestReportPayloadData> RefTests,
    string Timestamp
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
    bool Passed,
    string? Language,
    TimeSpan? Duration
);

/// <summary>
/// Payload for RefTest expiration check jobs
/// </summary>
public record RefTestExpirationPayload(
    Guid RefTestId,
    RefTestExpirationAction Action,
    long? ObservedVersion = null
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
