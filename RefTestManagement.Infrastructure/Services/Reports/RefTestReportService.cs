using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Services;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Handball.Belgium.RefTestManagement.Infrastructure.Services.Reports;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Services;


public class RefTestReportService(
    ILogger<RefTestReportService> logger,
    IEmailService emailService,
    LanguageConfiguration languageConfiguration,
    ILogoService logoService,
    ITranslationService translationService,
    ISettingsReader? settingsReader = null)
    : IRefTestReportService
{
    public async Task<bool> SendReportAsync(List<RefTestReportData> refTests, string[] recipientEmails,
        DateTime reportCreatedAtUtc, CancellationToken cancellationToken,
        Func<CancellationToken, Task<bool>> finalDeliverabilityCheck, ReportFormats formats = ReportFormats.Both)
    {
        if (formats is not (ReportFormats.Pdf or ReportFormats.Excel or ReportFormats.Both))
            throw new ArgumentOutOfRangeException(nameof(formats));

        if (recipientEmails.Length == 0)
        {
            ServiceLoggerMessages.LogNoReportRecipients(logger);
            return false;
        }

        var languages = await languageConfiguration.ForRenderingAsync(settingsReader, cancellationToken);
        var reportDate = BrusselsTime.ToLocal(reportCreatedAtUtc);
        var excelReport = formats.HasFlag(ReportFormats.Excel)
            ? RefTestReportExcelRenderer.Render(refTests, [.. languages], translationService)
            : null;
        var pdfReport = formats.HasFlag(ReportFormats.Pdf)
            ? RefTestReportPdfRenderer.Render(refTests, [.. languages],
                await logoService.GetLogoBytesAsync(cancellationToken), translationService, reportDate)
            : null;

        foreach (var recipientEmail in recipientEmails)
        {
            if (!await emailService.SendReportEmailAsync(recipientEmail, excelReport, pdfReport, reportDate,
                    refTests.Count, cancellationToken, finalDeliverabilityCheck))
                return false;
        }
        return true;
    }
}
