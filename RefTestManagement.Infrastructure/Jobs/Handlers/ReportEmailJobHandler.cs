using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Jobs;

/// <summary>
/// Sends the staff-facing summary report for a batch of RefTests.
/// </summary>
public sealed class ReportEmailJobHandler(
    IRefTestReportService reportService,
    ILogger<ReportEmailJobHandler> logger) : IJobHandler
{
    public async Task HandleAsync(Job job, CancellationToken cancellationToken)
    {
        var payload = JobPayload.Deserialize<ReportEmailPayload>(job, logger);

        if (payload.RefTests.Any(report => report.RefTestId == Guid.Empty))
        {
            throw new LegacyReportPayloadException(
                $"Report job {job.Id} has no per-RefTest association and was quarantined");
        }

        ServiceLoggerMessages.LogSendingReportEmail(logger, payload.RecipientEmails.Length);

        // Convert payload data to service data
        var refTests = payload.RefTests.Select(r => new RefTestReportData(
            r.TitleName,
            r.FirstName,
            r.LastName,
            r.StartedAt,
            r.CompletedAt,
            r.QuestionScore,
            r.QuestionTotal,
            r.AnswerScore,
            r.AnswerTotal,
            r.Percentage,
            r.Passed,
            r.Language,
            r.Duration)).ToList();

        // Keep the report date and the subject used for delivery deduplication stable across retries.
        await reportService.SendReportAsync(refTests, payload.RecipientEmails, job.CreatedAt, cancellationToken);
    }
}
