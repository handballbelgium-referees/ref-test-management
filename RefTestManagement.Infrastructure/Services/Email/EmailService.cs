using System.Globalization;
using System.Security.Cryptography;
using System.Collections.Immutable;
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

/// <summary>Mail, reports and exports share the operation's scoped reader, including every attachment.</summary>
internal static class RenderingLanguages
{
    internal static async Task<ImmutableArray<string>> ForRenderingAsync(this LanguageConfiguration deployment,
        ISettingsReader? reader, CancellationToken cancellationToken)
    {
        try
        {
            return reader is null ? [.. deployment.EnabledLanguages] :
                (await reader.ReadAsync(cancellationToken)).Values.EnabledLanguages;
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Queue failure details must never contain a configuration provider exception.
            throw new Application.Settings.SettingsValidationException("SETTINGS_UNAVAILABLE");
        }
    }
}

public class EmailService(
    ILogger<EmailService> logger,
    EmailConfiguration configuration,
    LanguageConfiguration languageConfiguration,
    IRefTestResultsPdfService pdfService,
    IEmailTemplateService templateService,
    ITranslationService translationService,
    HttpClient httpClient,
    JobExecutionContext? jobExecution = null,
    ISettingsReader? settingsReader = null)
    : IEmailService
{
    private const int MaxProviderRequestBytes = 20 * 1024 * 1024;
    private const int ProviderRequestHeadroomBytes = 256 * 1024;
    private const int MaxPersonalDataExportAttachments = 10;

    // Compiled regex for performance (allocated once)
    private static readonly Regex HtmlTagRegex = new("<[^>]*>", RegexOptions.Compiled);
    private static readonly Regex WhitespaceRegex = new(@"\s+", RegexOptions.Compiled);

    public async Task<bool> SendRefTestInvitationAsync(Guid refTestId, string name, string email, string token, int numberOfQuestions,
        int maxTimeInMinutes, RefTestWindow window, Func<CancellationToken, Task<bool>> finalDeliverabilityCheck,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(finalDeliverabilityCheck);
        var languages = await languageConfiguration.ForRenderingAsync(settingsReader, cancellationToken);
        var enabledLanguages = GetEnabledLanguagesForInvitation(token, languages);

        const string originalSubject = "Referees Handball Belgium RefTest - Invitation";
        var subject = languages[0] == "en" ? originalSubject :
            $"Referees Handball Belgium - {enabledLanguages[0].Translations["startButton"]}";
        var emailBody =
            await templateService.BuildCompleteInvitationEmailAsync(enabledLanguages, name, numberOfQuestions,
                maxTimeInMinutes, window);

        return await SendEmailAsync(DiagnosticOperation.Invitation, email, subject, emailBody,
            idempotencySubject: originalSubject, cancellationToken: cancellationToken,
            finalDeliverabilityCheck: finalDeliverabilityCheck, reconcileAmbiguousResponse: true);
    }

    public async Task<bool> SendRefTestScoreAsync(Guid refTestId, string name, string email, int questionScore,
        int answerScore, int totalQuestions, int answerTotal, double percentage,
        CancellationToken cancellationToken, ScoringOutcome outcome, ScoringPolicy? policy,
        Func<CancellationToken, Task<bool>> finalDeliverabilityCheck)
    {
        ArgumentNullException.ThrowIfNull(finalDeliverabilityCheck);
        EnsureGradedResult(outcome, policy);
        var languages = await languageConfiguration.ForRenderingAsync(settingsReader, cancellationToken);
        var enabledLanguages = GetEnabledLanguagesForResults(languages);
        const string originalSubject = "Referees Handball Belgium RefTest - Score";
        var subject = languages[0] == "en" ? originalSubject :
            $"Referees Handball Belgium RefTest - {enabledLanguages[0].Translations["score"]}";
        var body = await templateService.BuildCompleteResultsEmailAsync(enabledLanguages, name,
            questionScore, answerScore, totalQuestions, answerTotal, percentage, outcome, policy,
            enabledLanguagesDisplay: null);
        return await SendEmailAsync(DiagnosticOperation.Results, email, subject, body,
            idempotencySubject: originalSubject, cancellationToken: cancellationToken,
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
        const string originalSubject = "Referees Handball Belgium RefTest - Results";
        EnsureGradedResult(outcome, policy);

        var languages = await languageConfiguration.ForRenderingAsync(settingsReader, cancellationToken);
        var subject = languages[0] == "en" ? originalSubject :
            $"Referees Handball Belgium RefTest - {translationService.GetPdfResultsTranslations(languages[0])["resultsTitle"]}";
        var enabledLanguages = GetEnabledLanguagesForResults(languages);
        var enabledLanguagesDisplay = string.Join(", ", languages.Select(translationService.GetLanguageDisplayName));

        var emailBody = await templateService.BuildCompleteResultsEmailAsync(enabledLanguages, name, questionScore,
            answerScore, totalQuestions, answerTotal, percentage, outcome, policy, enabledLanguagesDisplay);

        // Generate PDF attachments sequentially to reduce memory pressure
        // Only one PDF is held in memory at a time, reducing peak memory usage by 75%
        var attachments = new List<EmailAttachment>();
        foreach (var lang in languages)
        {
            var pdfBytes = await pdfService.GenerateRefTestResultsPdfAsync(name, lang, questionScore, answerScore,
                totalQuestions, answerTotal, percentage, selectedAnswerIds, wrongQuestionIds, wrongAnswerIds,
                questionsWithCorrectAnswers, cancellationToken, outcome, policy);
            attachments.Add(new EmailAttachment($"RefTest_Results_{lang.ToUpperInvariant()}.pdf", pdfBytes));
        }

        return await SendEmailAsync(DiagnosticOperation.Results, email, subject, emailBody,
            attachments, originalSubject, cancellationToken,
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

    private async Task<bool> SendEmailAsync(DiagnosticOperation operation, string toEmail, string subject, string body,
        List<EmailAttachment>? attachments = null, string? idempotencySubject = null,
        CancellationToken cancellationToken = default,
        bool requireSuccessfulProviderResponse = false,
        Func<CancellationToken, Task<bool>>? finalDeliverabilityCheck = null,
        bool reconcileAmbiguousResponse = false)
    {
        if (string.IsNullOrWhiteSpace(configuration.BrevoApiKey))
        {
            ServiceLoggerMessages.LogMail(logger, MailSignal.NotConfigured);
            if (requireSuccessfulProviderResponse)
                throw new InvalidOperationException("The email provider is not configured.");
            return false;
        }

        var handoffStarted = false;
        try
        {
            // Create a plain text version using cached compiled regex
            var plainTextBody = HtmlTagRegex.Replace(body, "");
            plainTextBody = WhitespaceRegex.Replace(plainTextBody, " ").Trim();

            // Inside a job, the same job sending to the same recipient gets the same key on every
            // retry. The provider drops a repeat within its window, so a send whose response was
            // lost is not delivered twice when the job retries.
            // A locale edit between attempts must not change the original provider key.
            var idempotencyKey = jobExecution?.CurrentJobId is { } jobId
                ? IdempotencyKey(jobId, toEmail, idempotencySubject ?? subject)
                : (Guid?)null;

            // Prepare JSON payload for Brevo API with attachments
            var emailData = new
            {
                sender = new { name = configuration.FromName, email = configuration.FromEmail },
                to = new[] { new { email = toEmail } },
                subject,
                htmlContent = body,
                textContent = plainTextBody,

                // The queue owns the due instant, even for an older caller requesting scheduling.
                scheduledAt = (string?)null,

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
                if (!isStillDeliverable)
                    return false;
            }

            handoffStarted = true;
            using var response = await httpClient.PostAsync(brevoUrl, content, cancellationToken);

            if (response.IsSuccessStatusCode)
            {
                ServiceLoggerMessages.LogMail(logger, MailSignal.Accepted);
                return true;
            }

            // The provider refuses a key it saw within its window: an earlier attempt of this job
            // already handed the message over. The body is only inspected, never logged.
            if (idempotencyKey is not null
                && response.StatusCode == System.Net.HttpStatusCode.BadRequest
                && IsDuplicateDelivery(await response.Content.ReadAsStringAsync(cancellationToken)))
            {
                ServiceLoggerMessages.LogMail(logger, MailSignal.AlreadyAccepted);
                return true;
            }

            // A timeout or server failure can follow acceptance upstream. The result worker must
            // reconcile the attempted delivery before another stage can be sent.
            if (reconcileAmbiguousResponse &&
                (response.StatusCode == System.Net.HttpStatusCode.RequestTimeout || (int)response.StatusCode >= 500))
                throw new HttpRequestException("Uncertain email delivery.", null, response.StatusCode);

            // Legacy verification mail retries unsuccessful responses, including gateway failures.
            // Keep that policy separate from the narrower evidence required to report a refusal.
            var status = (int)response.StatusCode;
            var refused = status is >= 400 and < 500 and not 408;
            OperationalDiagnostic.Write(logger, refused ? DiagnosticCode.MailRejected : DiagnosticCode.MailFailed,
                operation, refused ? DiagnosticOutcome.Refused : DiagnosticOutcome.Failed, LogLevel.Warning, status: status);
            if (requireSuccessfulProviderResponse)
                throw new EmailException(status);
            return false;
        }
        catch (EmailException ex) when (ex.ConfirmedRejection)
        {
            // Keep the existing provider-response retry signal, including for verification mail.
            throw;
        }
        catch (OperationCanceledException) when (
            finalDeliverabilityCheck is not null
            && !handoffStarted
            && cancellationToken.IsCancellationRequested)
        {
            // The job handler relies on cancellation during the final database check to keep its
            // retry lease instead of recording a provider failure.
            throw;
        }
        catch (Exception ex)
        {
            // Once the request may have left this process, reconciliation takes precedence
            // over a transport error. No exception content crosses the provider boundary.
            var uncertain = handoffStarted && reconcileAmbiguousResponse;
            var cancelled = ex is OperationCanceledException && cancellationToken.IsCancellationRequested;
            var code = uncertain ? DiagnosticCode.DispatchUncertain
                : !cancelled && ex is TimeoutException or OperationCanceledException
                    ? DiagnosticCode.DependencyTimeout : DiagnosticCode.MailFailed;
            var outcome = uncertain ? DiagnosticOutcome.Unconfirmed
                : cancelled ? DiagnosticOutcome.Cancelled : DiagnosticOutcome.Failed;
            OperationalDiagnostic.Write(logger, code, operation, outcome,
                status: ex is HttpRequestException http ? (int?)http.StatusCode : null);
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

    public async Task<bool> SendReportEmailAsync(string recipientEmail, byte[]? excelReport, byte[]? pdfReport,
        DateTimeOffset reportDate, int refTestCount, CancellationToken cancellationToken,
        Func<CancellationToken, Task<bool>>? finalDeliverabilityCheck = null)
    {
        var formats = (excelReport is null ? ReportFormats.None : ReportFormats.Excel)
            | (pdfReport is null ? ReportFormats.None : ReportFormats.Pdf);
        if (formats == ReportFormats.None)
            throw new ArgumentException("At least one report attachment is required.");
        var local = BrusselsTime.ToLocal(reportDate);
        var languages = await languageConfiguration.ForRenderingAsync(settingsReader, cancellationToken);
        var enabledLanguages = GetEnabledLanguagesForReport(languages);
        var originalSubject = FormattableString.Invariant($"Referees Handball Belgium RefTest - Report - {local:dd-MM-yyyy}");
        var subject = languages[0] == "en" ? originalSubject : FormattableString.Invariant(
            $"Referees Handball Belgium - {enabledLanguages[0].Translations["subject"]} - {local:dd-MM-yyyy}");
        var timestamp = local.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        var emailBody = await templateService.BuildCompleteReportEmailAsync(enabledLanguages, local, refTestCount, formats);
        var attachments = new List<EmailAttachment>(2);
        if (excelReport is not null)
            attachments.Add(new($"RefTest_Report_{timestamp}.xlsx", excelReport));
        if (pdfReport is not null)
            attachments.Add(new($"RefTest_Report_{timestamp}.pdf", pdfReport));

        var sent = await SendEmailAsync(
            DiagnosticOperation.Report,
            recipientEmail,
            subject,
            emailBody,
            attachments,
            idempotencySubject: originalSubject,
            cancellationToken: cancellationToken,
            requireSuccessfulProviderResponse: true,
            finalDeliverabilityCheck: finalDeliverabilityCheck, reconcileAmbiguousResponse: true);

        if (sent)
            ServiceLoggerMessages.LogMail(logger, MailSignal.ReportSent);
        return sent;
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
        var languages = await languageConfiguration.ForRenderingAsync(settingsReader, cancellationToken);
        var enabledLanguages = languages
            .Select(lang => new LanguageContent(
                string.Empty,
                translationService.GetEmailApprovalNotificationTranslations(lang), lang))
            .ToList();

        var originalSubject = translationService.GetEmailApprovalNotificationTranslations(
            languageConfiguration.EnabledLanguages.FirstOrDefault() ?? "en")["subject"];

        var emailBody = await templateService.BuildCompleteApprovalNotificationEmailAsync(
            enabledLanguages, creatorName, titleValue, refTestItems, baseUrl);

        return await SendEmailAsync(
            DiagnosticOperation.Approval,
            approverEmail,
            enabledLanguages[0].Translations["subject"],
            emailBody,
            idempotencySubject: originalSubject,
            cancellationToken: cancellationToken,
            requireSuccessfulProviderResponse: true,
            finalDeliverabilityCheck: finalDeliverabilityCheck, reconcileAmbiguousResponse: true);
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
        var languages = await languageConfiguration.ForRenderingAsync(settingsReader, cancellationToken);
        var enabledLanguages = languages
            .Select(lang => new LanguageContent(
                string.Empty,
                translationService.GetEmailApprovalDecisionTranslations(lang, isApproved), lang))
            .ToList();

        var originalSubject = translationService.GetEmailApprovalDecisionTranslations(
            languageConfiguration.EnabledLanguages.FirstOrDefault() ?? "en", isApproved)["subject"];

        var emailBody = await templateService.BuildCompleteApprovalDecisionEmailAsync(
            enabledLanguages, approverName, isApproved, rejectionReason, titleValue, refTestItems);

        return await SendEmailAsync(
            DiagnosticOperation.Approval,
            creatorEmail,
            enabledLanguages[0].Translations["subject"],
            emailBody,
            idempotencySubject: originalSubject,
            cancellationToken: cancellationToken,
            requireSuccessfulProviderResponse: true,
            finalDeliverabilityCheck: finalDeliverabilityCheck, reconcileAmbiguousResponse: true);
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
        var languages = await languageConfiguration.ForRenderingAsync(settingsReader, cancellationToken);
        var enabledLanguages = languages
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
            DiagnosticOperation.Verification,
            recipientEmail,
            enabledLanguages[0].Translations["subject"],
            emailBody,
            idempotencySubject: translationService.GetEmailPersonalDataExportVerificationTranslations("en")["subject"],
            cancellationToken: cancellationToken,
            requireSuccessfulProviderResponse: true,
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
        var languages = await languageConfiguration.ForRenderingAsync(settingsReader, cancellationToken);
        var enabledLanguages = languages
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
            DiagnosticOperation.Verification,
            recipientEmail,
            enabledLanguages[0].Translations["subject"],
            emailBody,
            idempotencySubject: translationService.GetEmailPrivacyWithdrawalVerificationTranslations("en")["subject"],
            cancellationToken: cancellationToken,
            requireSuccessfulProviderResponse: true,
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

        var languages = await languageConfiguration.ForRenderingAsync(settingsReader, cancellationToken);
        var enabledLanguages = languages
            .Select(language => new LanguageContent(
                string.Empty,
                translationService.GetEmailPersonalDataExportDeliveryTranslations(language), language))
            .ToList();
        var emailBody = await templateService.BuildCompletePersonalDataExportDeliveryEmailAsync(
            enabledLanguages);

        return await SendEmailAsync(
            DiagnosticOperation.Export,
            recipientEmail,
            enabledLanguages[0].Translations["subject"],
            emailBody,
            attachments.ToList(),
            idempotencySubject: translationService.GetEmailPersonalDataExportDeliveryTranslations("en")["subject"],
            cancellationToken: cancellationToken,
            requireSuccessfulProviderResponse: true,
            finalDeliverabilityCheck: finalDeliverabilityCheck, reconcileAmbiguousResponse: true);
    }

    private List<LanguageContent> GetEnabledLanguagesForInvitation(string token, ImmutableArray<string> languages)
    {
        var baseUrl = configuration.BaseUrl.TrimEnd('/');
        return languages
            .Select(lang => new LanguageContent(
                $"{baseUrl}/ref-test?lang={Uri.EscapeDataString(lang)}#{Uri.EscapeDataString(token)}",
                translationService.GetEmailInvitationTranslations(lang), lang))
            .ToList();
    }

    private List<LanguageContent> GetEnabledLanguagesForResults(ImmutableArray<string> languages)
    {
        return languages
            .Select(lang => new LanguageContent(
                string.Empty,
                translationService.GetEmailResultsTranslations(lang), lang
            ))
            .ToList();
    }

    private List<LanguageContent> GetEnabledLanguagesForReport(ImmutableArray<string> languages)
    {
        return languages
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
/// The legacy constructor accepts an address for caller compatibility only. Retaining even a
/// masked fragment in an exception would let it outlive the participant's erasure request.
/// </remarks>
public class EmailException : Exception
{
    public EmailException(string email) : base("Email delivery failed.") { }

    internal EmailException(int statusCode) : this(string.Empty)
    {
        ConfirmedRejection = true;
        StatusCode = statusCode is >= 100 and <= 599 ? statusCode : null;
    }

    public bool ConfirmedRejection { get; init; }
    public int? StatusCode { get; }
}
