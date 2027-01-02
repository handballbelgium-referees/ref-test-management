using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.Abstractions;

/// <summary>Queue timing and the presence of a live job for an existing result obligation.</summary>
public interface IResultDeliveryTiming
{
    int DelayMinutes { get; }
    Task<int> GetDelayMinutesAsync(CancellationToken ct) => Task.FromResult(DelayMinutes);
    Task<bool> IsScheduledAsync(ResultDeliveryIntent intent, CancellationToken ct);
}

public interface IEmailService
{
    Task<bool> SendRefTestInvitationAsync(Guid refTestId, string name, string email, string token, int numberOfQuestions,
        int maxTimeInMinutes, RefTestWindow window, Func<CancellationToken, Task<bool>> finalDeliverabilityCheck,
        CancellationToken cancellationToken);

    /// <summary>Send the published grade without loading the questions or attaching a review.</summary>
    /// <returns>True when accepted, false when suppressed or rejected. Transport failures throw.</returns>
    Task<bool> SendRefTestScoreAsync(Guid refTestId, string name, string email, int questionScore,
        int answerScore, int totalQuestions, int answerTotal, double percentage,
        CancellationToken cancellationToken, ScoringOutcome outcome, ScoringPolicy? policy,
        Func<CancellationToken, Task<bool>> finalDeliverabilityCheck) => throw new NotSupportedException();

    Task<bool> SendRefTestResultsAsync(Guid refTestId, string name, string email, int questionScore, int answerScore, int totalQuestions,
        int answerTotal, double percentage, List<string> selectedAnswerIds, List<string> wrongQuestionIds,
        List<string> wrongAnswerIds, List<Question> questionsWithCorrectAnswers, bool scheduleEmail,
        CancellationToken cancellationToken, ScoringOutcome outcome, ScoringPolicy? policy,
        Func<CancellationToken, Task<bool>> finalDeliverabilityCheck);

    /// <summary>A null file omits that attachment. At least one rendered report is required.</summary>
    Task<bool> SendReportEmailAsync(string recipientEmail, byte[]? excelReport, byte[]? pdfReport, DateTimeOffset reportDate,
        int refTestCount, CancellationToken cancellationToken,
        Func<CancellationToken, Task<bool>>? finalDeliverabilityCheck = null);

    /// <summary>
    /// The legacy <c>baseUrl</c> argument is ignored. The sender uses only the approved
    /// application origin of the deployment delivering the notification.
    /// </summary>
    Task<bool> SendApprovalNotificationAsync(
        string approverName,
        string approverEmail,
        string creatorName,
        string? titleValue,
        List<(string FullName, string Email, RefTestWindow Window)> refTestItems,
        string baseUrl,
        Func<CancellationToken, Task<bool>> finalDeliverabilityCheck,
        CancellationToken cancellationToken);

    Task<bool> SendApprovalDecisionAsync(
        string creatorName,
        string creatorEmail,
        string approverName,
        bool isApproved,
        string? rejectionReason,
        string? titleValue,
        List<(string FullName, string Email, RefTestWindow Window)> refTestItems,
        Func<CancellationToken, Task<bool>> finalDeliverabilityCheck,
        CancellationToken cancellationToken);

    Task<bool> SendPersonalDataExportVerificationAsync(
        string recipientEmail,
        string challengeKey,
        DateTime expiresAt,
        Func<CancellationToken, Task<bool>> finalDeliverabilityCheck,
        CancellationToken cancellationToken);

    Task<bool> SendPrivacyWithdrawalVerificationAsync(
        string recipientEmail,
        string challengeKey,
        DateTime expiresAt,
        Func<CancellationToken, Task<bool>> finalDeliverabilityCheck,
        CancellationToken cancellationToken);

    Task<bool> SendPersonalDataExportAsync(
        string recipientEmail,
        IReadOnlyList<EmailAttachment> attachments,
        Func<CancellationToken, Task<bool>> finalDeliverabilityCheck,
        CancellationToken cancellationToken);
}

public record EmailAttachment(string FileName, byte[] Content);
