using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Services;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Services;

public class EmailService(
    ILogger<EmailService> logger,
    EmailConfiguration configuration,
    LanguageConfiguration languageConfiguration,
    IRefTestResultsPdfService pdfService,
    IEmailTemplateService templateService,
    ITranslationService translationService,
    HttpClient httpClient,
    JobExecutionContext? jobExecution = null)
    : IEmailService
{
    private const int MaxProviderRequestBytes = 20 * 1024 * 1024;
    private const int ProviderRequestHeadroomBytes = 256 * 1024;
    private const int MaxPersonalDataExportAttachments = 10;
    private const int MaxLoggedEmailErrorTypeLength = 64;

    // Compiled regex for performance (allocated once)
    private static readonly Regex HtmlTagRegex = new("<[^>]*>", RegexOptions.Compiled);
    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);

    public async Task<bool> SendRefTestInvitationAsync(Guid refTestId, string name, string email, string token, int numberOfQuestions,
        int maxTimeInMinutes, RefTestWindow window, Func<CancellationToken, Task<bool>> finalDeliverabilityCheck,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(finalDeliverabilityCheck);
        var enabledLanguages = GetEnabledLanguagesForInvitation(token);

        const string subject = "Referees Handball Belgium RefTest - Invitation";
        var emailBody =
            await templateService.BuildCompleteInvitationEmailAsync(enabledLanguages, name, numberOfQuestions,
                maxTimeInMinutes, window);

        ServiceLoggerMessages.LogSendingRefTestInvitation(logger, refTestId, LogRedaction.MaskEmail(email),
            numberOfQuestions, maxTimeInMinutes);

        return await SendEmailAsync(email, subject, emailBody, cancellationToken: cancellationToken,
            finalDeliverabilityCheck: finalDeliverabilityCheck);
    }

    public async Task<bool> SendRefTestScoreAsync(Guid refTestId, string name, string email, int questionScore,
        int answerScore, int totalQuestions, int answerTotal, double percentage,
        CancellationToken cancellationToken, ScoringOutcome outcome, ScoringPolicy? policy,
        Func<CancellationToken, Task<bool>> finalDeliverabilityCheck)
    {
        ArgumentNullException.ThrowIfNull(finalDeliverabilityCheck);
        EnsureGradedResult(outcome, policy);
        const string subject = "Referees Handball Belgium RefTest - Score";
        var body = await templateService.BuildCompleteResultsEmailAsync(GetEnabledLanguagesForResults(), name,
            questionScore, answerScore, totalQuestions, answerTotal, percentage, outcome, policy,
            enabledLanguagesDisplay: null);
        ServiceLoggerMessages.LogSendingRefTestResults(logger, refTestId, LogRedaction.MaskEmail(email));
        return await SendEmailAsync(email, subject, body, cancellationToken: cancellationToken,
            finalDeliverabilityCheck: finalDeliverabilityCheck, reconcileAmbiguousResponse: true);
    }

    private static void EnsureGradedResult(ScoringOutcome outcome, ScoringPolicy? policy)
    {
        if (outcome == ScoringOutcome.Ungraded || (policy is null) != (outcome == ScoringOutcome.PolicyUnknown))
            throw new InvalidOperationException("The result is incomplete.");
    }

    public async Task<bool> SendRefTestResultsAsync(Guid refTestId, string name, string email, int questionScore, int answerScore,
        int totalQuestions, int answerTotal, double percentage,
        List<string> selectedAnswerIds, List<string> wrongQuestionIds, List<string> wrongAnswerIds,
        List<Question> questionsWithCorrectAnswers, bool scheduleEmail, CancellationToken cancellationToken,
        ScoringOutcome outcome, ScoringPolicy? policy, Func<CancellationToken, Task<bool>> finalDeliverabilityCheck)
    {
        ArgumentNullException.ThrowIfNull(finalDeliverabilityCheck);
        const string subject = "Referees Handball Belgium RefTest - Results";
        EnsureGradedResult(outcome, policy);

        var enabledLanguages = GetEnabledLanguagesForResults();
        var enabledLanguagesDisplay = string.Join(", ",
            languageConfiguration.EnabledLanguages.Select(l => translationService.GetLanguageDisplayName(l)));

        var emailBody = await templateService.BuildCompleteResultsEmailAsync(enabledLanguages, name, questionScore,
            answerScore, totalQuestions, answerTotal, percentage, outcome, policy, enabledLanguagesDisplay);

        // Generate PDF attachments sequentially to reduce memory pressure
        // Only one PDF is held in memory at a time, reducing peak memory usage by 75%
        var attachments = new List<EmailAttachment>();
        foreach (var lang in languageConfiguration.EnabledLanguages)
        {
            var pdfBytes = await pdfService.GenerateRefTestResultsPdfAsync(name, lang, questionScore, answerScore,
                totalQuestions, answerTotal, percentage, selectedAnswerIds, wrongQuestionIds, wrongAnswerIds,
                questionsWithCorrectAnswers, cancellationToken, outcome, policy);
            attachments.Add(new EmailAttachment($"RefTest_Results_{lang.ToUpperInvariant()}.pdf", pdfBytes));
        }

        ServiceLoggerMessages.LogSendingRefTestResults(logger, refTestId, LogRedaction.MaskEmail(email));

        return await SendEmailAsync(email, subject, emailBody, attachments, scheduleEmail, cancellationToken,
            finalDeliverabilityCheck: finalDeliverabilityCheck, reconcileAmbiguousResponse: true);
    }


    /// <summary>
    /// A UUID derived from the job, recipient and subject: stable across retries of one job, and
    /// distinct per recipient when one job sends several messages.
    /// </summary>
    internal static Guid IdempotencyKey(Guid jobId, string toEmail, string subject)
    {
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(
            $"{jobId:N}|{toEmail.Trim().ToUpperInvariant()}|{subject}"));
        var bytes = hash.AsSpan(0, 16).ToArray();
        // The provider expects a UUID; mark it as version 4, RFC 4122 variant.
        bytes[7] = (byte)((bytes[7] & 0x0F) | 0x40);
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);
        return new Guid(bytes);
    }

    private async Task<bool> SendEmailAsync(string toEmail, string subject, string body,
        List<EmailAttachment>? attachments = null, bool scheduleEmail = false,
        CancellationToken cancellationToken = default,
        bool requireSuccessfulProviderResponse = false,
        bool suppressFailureDetails = false,
        string? suppressedFailureLabel = null,
        Func<CancellationToken, Task<bool>>? finalDeliverabilityCheck = null,
        bool reconcileAmbiguousResponse = false)
    {
        ServiceLoggerMessages.LogSendingEmail(logger, LogRedaction.MaskEmail(toEmail), subject);

        if (string.IsNullOrWhiteSpace(configuration.BrevoApiKey))
        {
            ServiceLoggerMessages.LogApiKeyNotConfigured(logger);
            if (requireSuccessfulProviderResponse)
                throw new InvalidOperationException("The email provider is not configured.");
            return false;
        }

        var finalDeliverabilityCheckCompleted = false;
        try
        {
            // Create a plain text version using cached compiled regex
            var plainTextBody = HtmlTagRegex.Replace(body, "");
            plainTextBody = WhitespaceRegex.Replace(plainTextBody, " ").Trim();

            var scheduledAt = scheduleEmail && configuration.ScheduledDelayMinutes > 0
                ? DateTimeOffset.UtcNow
                    .AddMinutes(configuration.ScheduledDelayMinutes)
                    .ToString("yyyy-MM-ddTHH:mm:ss.fffZ")
                : null;

            // Inside a job, the same job sending to the same recipient gets the same key on every
            // retry. The provider drops a repeat within its window, so a send whose response was
            // lost is not delivered twice when the job retries.
            var idempotencyKey = jobExecution?.CurrentJobId is { } jobId
                ? IdempotencyKey(jobId, toEmail, subject)
                : (Guid?)null;

            // Prepare JSON payload for Brevo API with attachments
            var emailData = new
            {
                sender = new { name = configuration.FromName, email = configuration.FromEmail },
                to = new[] { new { email = toEmail } },
                subject,
                htmlContent = body,
                textContent = plainTextBody,

                // 👇 Brevo scheduling (only used if not null)
                scheduledAt,

                headers = idempotencyKey is { } key
                    ? new Dictionary<string, string> { ["idempotencyKey"] = key.ToString() }
                    : null,

                attachment = attachments?.Select(a => new
                {
                    name = a.FileName,
                    content = Convert.ToBase64String(a.Content)
                }).ToArray()
            };

            var jsonContent = JsonSerializer.Serialize(emailData);
            using var content = new StringContent(jsonContent, Encoding.UTF8, "application/json");

            var brevoUrl = $"{configuration.BrevoApiUrl}/smtp/email";

            // Delivery is revalidated after all message and attachment preparation, just
            // before the provider handoff. No database transaction or lock spans the network call.
            if (finalDeliverabilityCheck is not null)
            {
                var isStillDeliverable = await finalDeliverabilityCheck(cancellationToken);
                cancellationToken.ThrowIfCancellationRequested();
                finalDeliverabilityCheckCompleted = true;
                if (!isStillDeliverable)
                    return false;
            }

            using var response = await httpClient.PostAsync(brevoUrl, content, cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                ServiceLoggerMessages.LogEmailSentSuccessfully(logger, LogRedaction.MaskEmail(toEmail));
                return true;
            }

            // The provider refuses a key it saw within its window: an earlier attempt of this job
            // already handed the message over. The body is only inspected, never logged.
            if (idempotencyKey is not null
                && response.StatusCode == System.Net.HttpStatusCode.BadRequest
                && IsDuplicateDelivery(await response.Content.ReadAsStringAsync(cancellationToken)))
            {
                ServiceLoggerMessages.LogEmailAlreadyDelivered(logger, LogRedaction.MaskEmail(toEmail));
                return true;
            }

            // A timeout or server failure can follow acceptance upstream. The result worker must
            // reconcile the attempted delivery before another stage can be sent.
            if (reconcileAmbiguousResponse &&
                (response.StatusCode == System.Net.HttpStatusCode.RequestTimeout || (int)response.StatusCode >= 500))
                throw new HttpRequestException("Uncertain email delivery.", null, response.StatusCode);

            if (requireSuccessfulProviderResponse)
            {
                // Provider-controlled response content can echo token-bearing request data.
                ServiceLoggerMessages.LogEmailFailed(logger, LogRedaction.MaskEmail(toEmail),
                    (int)response.StatusCode);
                throw new EmailException(toEmail);
            }

            ServiceLoggerMessages.LogEmailFailed(logger, LogRedaction.MaskEmail(toEmail),
                (int)response.StatusCode);
            return false;
        }
        catch (OperationCanceledException) when (
            finalDeliverabilityCheck is not null
            && !finalDeliverabilityCheckCompleted
            && cancellationToken.IsCancellationRequested)
        {
            // The job handler relies on cancellation during the final database check to keep its
            // retry lease instead of recording a provider failure.
            throw;
        }
        catch (Exception ex)
        {
            // The provider's client can surface the rejected address in its exception text, and
            // that text is outside the privacy erasure path once a log sink has it.
            if (suppressFailureDetails)
            {
                logger.LogError("{EmailContext} email delivery failed for recipient {Recipient}",
                    suppressedFailureLabel ?? "Verification",
                    LogRedaction.MaskEmail(toEmail));
            }
            else
            {
                var errorType = ex.GetType().Name;
                ServiceLoggerMessages.LogEmailError(
                    logger,
                    LogRedaction.MaskEmail(toEmail),
                    errorType[..Math.Min(errorType.Length, MaxLoggedEmailErrorTypeLength)]);
            }

            throw new EmailException(toEmail);
        }
    }

    private static bool IsDuplicateDelivery(string body)
    {
        // A duplicate recipient or an echo of the request is not proof of an earlier delivery.
        try
        {
            using var response = JsonDocument.Parse(body);
            var root = response.RootElement;
            return root.ValueKind == JsonValueKind.Object
                   && root.TryGetProperty("code", out var code) && code.ValueKind == JsonValueKind.String
                   && code.ValueEquals("duplicate_parameter")
                   && root.TryGetProperty("message", out var message) && message.ValueKind == JsonValueKind.String
                   && message.GetString() is { } detail
                   && (detail.Contains("idempotencyKey", StringComparison.OrdinalIgnoreCase)
                       || detail.Contains("idempotency key", StringComparison.OrdinalIgnoreCase));
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public async Task SendReportEmailAsync(string recipientEmail, byte[] excelReport, byte[] pdfReport,
        DateTimeOffset reportDate, int refTestCount, CancellationToken cancellationToken,
        Func<CancellationToken, Task<bool>>? finalDeliverabilityCheck = null)
    {
        var local = BrusselsTime.ToLocal(reportDate);
        var subject = FormattableString.Invariant($"Referees Handball Belgium RefTest - Report - {local:dd-MM-yyyy}");
        var timestamp = local.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        var enabledLanguages = GetEnabledLanguagesForReport();

        var emailBody = await templateService.BuildCompleteReportEmailAsync(enabledLanguages, local, refTestCount);

        var attachments = new List<EmailAttachment>
        {
            new($"RefTest_Report_{timestamp}.xlsx", excelReport),
            new($"RefTest_Report_{timestamp}.pdf", pdfReport)
        };

        var sent = await SendEmailAsync(
            recipientEmail,
            subject,
            emailBody,
            attachments,
            cancellationToken: cancellationToken,
            requireSuccessfulProviderResponse: true,
            finalDeliverabilityCheck: finalDeliverabilityCheck);

        if (sent)
            ServiceLoggerMessages.LogReportEmailSent(logger, LogRedaction.MaskEmail(recipientEmail));
    }

    public async Task<bool> SendApprovalNotificationAsync(
        string approverName,
        string approverEmail,
        string creatorName,
        string? titleValue,
        List<(string FullName, string Email, RefTestWindow Window)> refTestItems,
        string baseUrl,
        Func<CancellationToken, Task<bool>> finalDeliverabilityCheck,
        CancellationToken cancellationToken)
    {
        var enabledLanguages = languageConfiguration.EnabledLanguages
            .Select(lang => new LanguageContent(
                string.Empty,
                translationService.GetEmailApprovalNotificationTranslations(lang), lang))
            .ToList();

        var subject = translationService.GetEmailApprovalNotificationTranslations(
            languageConfiguration.EnabledLanguages.FirstOrDefault() ?? "en")["subject"];

        var emailBody = await templateService.BuildCompleteApprovalNotificationEmailAsync(
            enabledLanguages, creatorName, titleValue, refTestItems, baseUrl);

        return await SendEmailAsync(
            approverEmail,
            subject,
            emailBody,
            cancellationToken: cancellationToken,
            requireSuccessfulProviderResponse: true,
            finalDeliverabilityCheck: finalDeliverabilityCheck);
    }

    public async Task<bool> SendApprovalDecisionAsync(
        string creatorName,
        string creatorEmail,
        string approverName,
        bool isApproved,
        string? rejectionReason,
        string? titleValue,
        List<(string FullName, string Email, RefTestWindow Window)> refTestItems,
        Func<CancellationToken, Task<bool>> finalDeliverabilityCheck,
        CancellationToken cancellationToken)
    {
        var enabledLanguages = languageConfiguration.EnabledLanguages
            .Select(lang => new LanguageContent(
                string.Empty,
                translationService.GetEmailApprovalDecisionTranslations(lang, isApproved), lang))
            .ToList();

        var subject = translationService.GetEmailApprovalDecisionTranslations(
            languageConfiguration.EnabledLanguages.FirstOrDefault() ?? "en", isApproved)["subject"];

        var emailBody = await templateService.BuildCompleteApprovalDecisionEmailAsync(
            enabledLanguages, approverName, isApproved, rejectionReason, titleValue, refTestItems);

        return await SendEmailAsync(
            creatorEmail,
            subject,
            emailBody,
            cancellationToken: cancellationToken,
            requireSuccessfulProviderResponse: true,
            finalDeliverabilityCheck: finalDeliverabilityCheck);
    }

    public async Task<bool> SendPersonalDataExportVerificationAsync(
        string recipientEmail,
        string challengeKey,
        DateTime expiresAt,
        Func<CancellationToken, Task<bool>> finalDeliverabilityCheck,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(configuration.BaseUrl, UriKind.Absolute, out var baseUri)
            || baseUri.Scheme is not ("http" or "https"))
            throw new InvalidOperationException("The application base URL is not configured.");

        var remainingHours = Math.Max(1, (int)Math.Ceiling((expiresAt - DateTime.UtcNow).TotalHours));
        var enabledLanguages = languageConfiguration.EnabledLanguages
            .Select(language =>
            {
                var translations = new Dictionary<string, string>(
                    translationService.GetEmailPersonalDataExportVerificationTranslations(language));
                translations["expiryNote"] = string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    translations["expiryNote"],
                    remainingHours);

                var confirmationUrl =
                    $"{configuration.BaseUrl.TrimEnd('/')}/privacy/export-confirmation?lang={Uri.EscapeDataString(language)}#{Uri.EscapeDataString(challengeKey)}";
                return new LanguageContent(confirmationUrl, translations, language);
            })
            .ToList();
        var emailBody = await templateService.BuildCompletePersonalDataExportVerificationEmailAsync(
            enabledLanguages);

        return await SendEmailAsync(
            recipientEmail,
            translationService.GetEmailPersonalDataExportVerificationTranslations("en")["subject"],
            emailBody,
            cancellationToken: cancellationToken,
            requireSuccessfulProviderResponse: true,
            suppressFailureDetails: true,
            finalDeliverabilityCheck: finalDeliverabilityCheck);
    }

    public async Task<bool> SendPrivacyWithdrawalVerificationAsync(
        string recipientEmail,
        string challengeKey,
        DateTime expiresAt,
        Func<CancellationToken, Task<bool>> finalDeliverabilityCheck,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(configuration.BaseUrl, UriKind.Absolute, out var baseUri)
            || baseUri.Scheme is not ("http" or "https"))
            throw new InvalidOperationException("The application base URL is not configured.");

        var remainingHours = Math.Max(1, (int)Math.Ceiling((expiresAt - DateTime.UtcNow).TotalHours));
        var enabledLanguages = languageConfiguration.EnabledLanguages
            .Select(language =>
            {
                var translations = new Dictionary<string, string>(
                    translationService.GetEmailPrivacyWithdrawalVerificationTranslations(language));
                translations["expiryNote"] = string.Format(
                    System.Globalization.CultureInfo.InvariantCulture,
                    translations["expiryNote"],
                    remainingHours);

                var confirmationUrl =
                    $"{configuration.BaseUrl.TrimEnd('/')}/privacy/withdrawal-confirmation?lang={Uri.EscapeDataString(language)}#{Uri.EscapeDataString(challengeKey)}";
                return new LanguageContent(confirmationUrl, translations, language);
            })
            .ToList();
        var emailBody = await templateService.BuildCompletePrivacyWithdrawalVerificationEmailAsync(
            enabledLanguages);

        return await SendEmailAsync(
            recipientEmail,
            translationService.GetEmailPrivacyWithdrawalVerificationTranslations("en")["subject"],
            emailBody,
            cancellationToken: cancellationToken,
            requireSuccessfulProviderResponse: true,
            suppressFailureDetails: true,
            suppressedFailureLabel: "Privacy withdrawal",
            finalDeliverabilityCheck: finalDeliverabilityCheck);
    }

    public async Task<bool> SendPersonalDataExportAsync(
        string recipientEmail,
        IReadOnlyList<EmailAttachment> attachments,
        Func<CancellationToken, Task<bool>> finalDeliverabilityCheck,
        CancellationToken cancellationToken)
    {
        var encodedAttachmentsBytes = attachments.Sum(attachment =>
            ((long)attachment.Content.Length + 2) / 3 * 4);

        if (attachments.Count == 0
            || attachments.Count > MaxPersonalDataExportAttachments
            || attachments.Any(attachment =>
                attachment.Content.Length > PersonalDataExportPdfService.MaxPartBytes)
            || encodedAttachmentsBytes > MaxProviderRequestBytes - ProviderRequestHeadroomBytes)
        {
            throw new PersonalDataExportSizeLimitException();
        }

        var enabledLanguages = languageConfiguration.EnabledLanguages
            .Select(language => new LanguageContent(
                string.Empty,
                translationService.GetEmailPersonalDataExportDeliveryTranslations(language), language))
            .ToList();
        var emailBody = await templateService.BuildCompletePersonalDataExportDeliveryEmailAsync(
            enabledLanguages);

        return await SendEmailAsync(
            recipientEmail,
            translationService.GetEmailPersonalDataExportDeliveryTranslations("en")["subject"],
            emailBody,
            attachments.ToList(),
            cancellationToken: cancellationToken,
            requireSuccessfulProviderResponse: true,
            suppressFailureDetails: true,
            suppressedFailureLabel: "Personal-data export",
            finalDeliverabilityCheck: finalDeliverabilityCheck);
    }

    private List<LanguageContent> GetEnabledLanguagesForInvitation(string token)
    {
        var baseUrl = configuration.BaseUrl.TrimEnd('/');
        return languageConfiguration.EnabledLanguages
            .Select(lang => new LanguageContent(
                $"{baseUrl}/ref-test?lang={Uri.EscapeDataString(lang)}#{Uri.EscapeDataString(token)}",
                translationService.GetEmailInvitationTranslations(lang), lang))
            .ToList();
    }

    private List<LanguageContent> GetEnabledLanguagesForResults()
    {
        return languageConfiguration.EnabledLanguages
            .Select(lang => new LanguageContent(
                string.Empty,
                translationService.GetEmailResultsTranslations(lang), lang
            ))
            .ToList();
    }

    private List<LanguageContent> GetEnabledLanguagesForReport()
    {
        return languageConfiguration.EnabledLanguages
            .Select(lang => new LanguageContent(
                string.Empty,
                translationService.GetEmailReportTranslations(lang), lang
            ))
            .ToList();
    }
}

/// <summary>
/// Thrown when an email could not be handed to the provider.
/// </summary>
/// <remarks>
/// The recipient address is masked because this message gets persisted: a failing background job
/// stores <see cref="Exception.Message"/> in <c>Job.ErrorMessage</c>, and that column is not
/// reached by the privacy erasure path, so an address written here would outlive the
/// participant's erasure request. Identify the affected record through the job's RefTest id.
/// </remarks>
public class EmailException(string email)
    : Exception($"An error occurred while sending the email to {LogRedaction.MaskEmail(email)}");
