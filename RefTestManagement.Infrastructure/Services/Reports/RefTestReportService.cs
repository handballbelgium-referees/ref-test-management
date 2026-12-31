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
    public async Task SendReportAsync(List<RefTestReportData> refTests, string[] recipientEmails,
        DateTime reportCreatedAtUtc, CancellationToken cancellationToken,
        Func<CancellationToken, Task<bool>> finalDeliverabilityCheck)
    {
        if (recipientEmails.Length == 0)
        {
            ServiceLoggerMessages.LogNoReportRecipients(logger);
            return;
        }

        var languages = await languageConfiguration.ForRenderingAsync(settingsReader, cancellationToken);
        // Download logo once for all PDFs
        var logo = await logoService.GetLogoBytesAsync(cancellationToken);

        var reportDate = BrusselsTime.ToLocal(reportCreatedAtUtc);
        var excelReport = RefTestReportExcelRenderer.Render(refTests, [.. languages], translationService);
        var pdfReport = RefTestReportPdfRenderer.Render(
            refTests, [.. languages], logo, translationService, reportDate);

        foreach (var recipientEmail in recipientEmails)
        {
            await emailService.SendReportEmailAsync(recipientEmail, excelReport, pdfReport, reportDate, refTests.Count,
                cancellationToken, finalDeliverabilityCheck);
        }
    }
}
