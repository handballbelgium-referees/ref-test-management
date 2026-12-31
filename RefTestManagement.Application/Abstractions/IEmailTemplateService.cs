using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.Abstractions;

/// <summary>
/// Service for generating HTML email templates
/// </summary>
public interface IEmailTemplateService
{
    // Complete email builders - build the entire email including logo fetch
    Task<string> BuildCompleteInvitationEmailAsync(List<LanguageContent> enabledLanguages,
        string name, int numberOfQuestions, int maxTimeInMinutes, RefTestWindow window);

    /// <summary>Render the published score. Only a full review supplies the languages of attached PDFs.</summary>
    Task<string> BuildCompleteResultsEmailAsync(List<LanguageContent> enabledLanguages,
        string name, int questionScore, int answerScore, int totalQuestions, int answerTotal, double percentage,
        ScoringOutcome outcome, ScoringPolicy? policy, string? enabledLanguagesDisplay);

    Task<string> BuildCompleteReportEmailAsync(List<LanguageContent> enabledLanguages,
        DateTimeOffset reportDate, int refTestCount, ReportFormats formats = ReportFormats.Both);

    Task<string> BuildCompleteApprovalNotificationEmailAsync(
        List<LanguageContent> enabledLanguages,
        string creatorName,
        string? titleValue,
        List<(string FullName, string Email, RefTestWindow Window)> refTestItems,
        string baseUrl);

    Task<string> BuildCompleteApprovalDecisionEmailAsync(
        List<LanguageContent> enabledLanguages,
        string approverName,
        bool isApproved,
        string? rejectionReason,
        string? titleValue,
        List<(string FullName, string Email, RefTestWindow Window)> refTestItems);

    Task<string> BuildCompletePersonalDataExportVerificationEmailAsync(
        List<LanguageContent> enabledLanguages);

    Task<string> BuildCompletePrivacyWithdrawalVerificationEmailAsync(
        List<LanguageContent> enabledLanguages);

    Task<string> BuildCompletePersonalDataExportDeliveryEmailAsync(
        List<LanguageContent> enabledLanguages);
}

public record LanguageContent(
    string RefTestUrl,
    IReadOnlyDictionary<string, string> Translations,
    string Language
);
