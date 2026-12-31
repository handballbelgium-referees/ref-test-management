using Handball.Belgium.RefTestManagement.Infrastructure.Services;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>
/// Every user-visible text must exist in all four locales. A key present in English but missing in
/// another language falls back silently or throws at render time, so compare the key sets here.
/// </summary>
public sealed class TranslationParityTests
{
    private static readonly string[] Locales = ["nl", "fr", "de"];

    public static TheoryData<string> TranslationSets() =>
    [
        "EmailInvitation", "EmailResults", "EmailReport", "EmailApprovalNotification",
        "EmailApprovalApproved", "EmailApprovalRejected", "EmailPersonalDataExportVerification",
        "EmailPersonalDataExportDelivery", "EmailPrivacyWithdrawalVerification", "PdfResults",
        "PdfPersonalDataExport", "PdfReport", "ReportColumns"
    ];

    private static IReadOnlyDictionary<string, string> Get(TranslationService service, string set, string language) =>
        set switch
        {
            "EmailInvitation" => service.GetEmailInvitationTranslations(language),
            "EmailResults" => service.GetEmailResultsTranslations(language),
            "EmailReport" => service.GetEmailReportTranslations(language),
            "EmailApprovalNotification" => service.GetEmailApprovalNotificationTranslations(language),
            "EmailApprovalApproved" => service.GetEmailApprovalDecisionTranslations(language, isApproved: true),
            "EmailApprovalRejected" => service.GetEmailApprovalDecisionTranslations(language, isApproved: false),
            "EmailPersonalDataExportVerification" => service.GetEmailPersonalDataExportVerificationTranslations(language),
            "EmailPersonalDataExportDelivery" => service.GetEmailPersonalDataExportDeliveryTranslations(language),
            "EmailPrivacyWithdrawalVerification" => service.GetEmailPrivacyWithdrawalVerificationTranslations(language),
            "PdfResults" => service.GetPdfResultsTranslations(language),
            "PdfPersonalDataExport" => service.GetPdfPersonalDataExportTranslations(language),
            "PdfReport" => service.GetPdfReportTranslations(language),
            "ReportColumns" => service.GetReportColumnTranslations(language),
            _ => throw new ArgumentOutOfRangeException(nameof(set), set, null)
        };

    [Theory]
    [InlineData("en", "Pass mark")]
    [InlineData("nl", "Slaaggrens")]
    [InlineData("fr", "Seuil de réussite")]
    [InlineData("de", "Bestehensgrenze")]
    public void ScoringLabelsAgreeAcrossResultsReportsAndExports(string locale, string threshold)
    {
        var service = new TranslationService();
        var email = service.GetEmailResultsTranslations(locale);
        Assert.Equal(threshold, email["scoringThreshold"]);
        Assert.DoesNotContain("PDF", email["scoreOnlyText"], StringComparison.OrdinalIgnoreCase);
        var export = service.GetPdfPersonalDataExportTranslations(locale);
        Assert.NotEqual(export["resultWithheld"], export["reviewWithheld"]);
        if (locale != "en")
        {
            Assert.NotEqual(service.GetEmailResultsTranslations("en")["scoreOnlyText"], email["scoreOnlyText"]);
            var english = service.GetPdfPersonalDataExportTranslations("en");
            Assert.NotEqual(english["resultWithheld"], export["resultWithheld"]);
            Assert.NotEqual(english["reviewWithheld"], export["reviewWithheld"]);
        }
        Assert.DoesNotContain("80", email["failedText"]);
        Assert.NotEqual(email["scoringUnknown"], email["scoringUngraded"]);
        string[] required = ["scoringThreshold", "scoringOutcome", "scoringPassed", "scoringFailed",
            "scoringUnknown", "scoringUngraded", "scoringCorrect", "scoringWrong", "scoringMissed",
            "scoringNegative", "scoringSelectAll", "scoringYes", "scoringNo"];
        foreach (var set in new[] { "PdfResults", "PdfPersonalDataExport", "PdfReport", "ReportColumns" })
        {
            var translations = Get(service, set, locale);
            foreach (var key in required)
                Assert.Equal(email[key], translations[key]);
        }
    }

    [Theory]
    [InlineData("en")]
    [InlineData("nl")]
    [InlineData("fr")]
    [InlineData("de")]
    public void ReportMailMatchesTheLocalizedTitleAndEachAttachmentChoice(string locale)
    {
        var service = new TranslationService();
        var text = service.GetEmailReportTranslations(locale);
        Assert.Equal(service.GetPdfReportTranslations(locale)["Report"], text["subject"]);
        Assert.Contains("PDF", text["pdfAttachmentText"], StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Excel", text["pdfAttachmentText"], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Excel", text["excelAttachmentText"], StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("PDF", text["excelAttachmentText"], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("PDF", text["attachmentText"], StringComparison.OrdinalIgnoreCase);
        Assert.Contains("Excel", text["attachmentText"], StringComparison.OrdinalIgnoreCase);
        if (locale != "en")
        {
            var english = service.GetEmailReportTranslations("en");
            foreach (var key in new[] { "pdfAttachmentText", "excelAttachmentText", "attachmentText" })
                Assert.NotEqual(english[key], text[key]);
        }
    }

    [Theory]
    [MemberData(nameof(TranslationSets))]
    public void EveryLocaleHasTheEnglishKeysAndNoOthers(string set)
    {
        var service = new TranslationService();
        var english = Get(service, set, "en").Keys.Order().ToArray();
        Assert.NotEmpty(english);

        foreach (var locale in Locales)
        {
            var translations = Get(service, set, locale);
            Assert.Equal(english, translations.Keys.Order());
            Assert.All(translations, entry => Assert.False(string.IsNullOrWhiteSpace(entry.Value),
                $"{set}/{locale}/{entry.Key} is empty"));
        }
    }
}
