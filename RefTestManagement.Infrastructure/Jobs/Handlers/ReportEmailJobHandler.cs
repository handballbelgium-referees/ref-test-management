using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Jobs;

/// <summary>
/// Sends the staff-facing summary report for a batch of RefTests.
/// </summary>
public sealed class ReportEmailJobHandler(
    IRefTestReportService reportService,
    IRefTestReportDataSource reportDataSource,
    ILogger<ReportEmailJobHandler> logger,
    RefTestManagementContext context,
    TimeProvider? clock = null,
    FeatureAccess? features = null,
    MailDispatchReceiptStore? receipts = null,
    ReportConfiguration? configuration = null) : IJobHandler
{
    public async Task HandleAsync(Job job, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (job.Status is not (JobStatus.Pending or JobStatus.Processing))
            return;

        ReportEmailPayload payload;
        try
        {
            payload = JobPayload.Deserialize<ReportEmailPayload>(job, logger);
        }
        catch (ArgumentException)
        {
            // A malformed policy can fail its constructor before JSON deserialization completes.
            throw Quarantine();
        }

        if (payload.Version is not (0 or 1 or 2) || payload.RefTests is not { Count: > 0 } ||
            payload.Version < 2 && (payload.Formats != null || payload.SettingsRevision != null) ||
            payload.Version == 2 && (payload.SettingsRevision is not >= 0 ||
                payload.Formats is not (ReportFormats.Pdf or ReportFormats.Excel or ReportFormats.Both)) ||
            payload.RecipientEmails is not { Length: > 0 } || payload.RecipientEmails.Any(string.IsNullOrWhiteSpace))
            throw Quarantine();

        if (payload.RefTests.Any(report => report is null || report.RefTestId == Guid.Empty))
        {
            throw new LegacyReportPayloadException(
                $"Report job {job.Id} has no per-RefTest association and was quarantined");
        }

        // Old reports compared against live configuration. Only an identifiable historical
        // completion can be retained, and its old pass/fail flag is never evidence.
        var captured = new Dictionary<Guid, RefTestReportPayloadData>();
        foreach (var row in payload.RefTests)
        {
            if (payload.Version == 0 && (row.Status != null || row.CompletionId != null ||
                row.ScoringPolicy != null || row.Percentage == null || row.CompletedAt == null))
                throw Quarantine();

            var snapshot = payload.Version == 0 ? row with { Passed = null, Status = RefTestStatus.Completed } : row;
            if (snapshot.Status is null || (snapshot.Status == RefTestStatus.Completed && snapshot.CompletedAt == null)
                || !captured.TryAdd(row.RefTestId, snapshot))
                throw Quarantine();
        }

        var stale = false;
        async Task<bool> IsCurrentAsync(CancellationToken token)
        {
            if (stale)
                return false;
            var current = await reportDataSource.GetAsync(captured.Keys, token);
            // Losing the worker lease is retryable. A newer claim may still have a valid report.
            if (job.Status == JobStatus.Processing)
                await ResultEmailJobHandler.RequireCurrentClaimAsync(context, job,
                    (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime, token);
            stale = current.Count != captured.Count ||
                current.Any(row => !row.CanSend || !captured.TryGetValue(row.RefTestId, out var saved) || saved != row.Capture());
            return !stale;
        }

        async Task<bool> CanDeliverAsync(CancellationToken token)
        {
            if (!await IsCurrentAsync(token))
                return false;
            // A changed deployment may remove destinations. Never expand or silently edit
            // the reviewed recipient set, including between two successful provider calls.
            var now = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
            if (configuration is null || payload.RecipientEmails.Any(address =>
                    !configuration.RecipientEmails.Contains(address.Trim(), StringComparer.OrdinalIgnoreCase)))
            {
                job.RetireDelivery(JobDisposition.ReissueRequired, now);
                return false;
            }
            return await FeatureDispatchPolicy.AllowAsync(job, features, now, token, payload);
        }

        if (!await CanDeliverAsync(cancellationToken))
        {
            if (stale) throw Quarantine();
            return;
        }

        ServiceLoggerMessages.LogSendingReportEmail(logger, payload.RecipientEmails.Length);
        var refTests = captured.Values.Select(r => new RefTestReportData(
            r.TitleName, r.FirstName, r.LastName, r.StartedAt, r.CompletedAt, r.QuestionScore, r.QuestionTotal,
            r.AnswerScore, r.AnswerTotal, r.Percentage, ScoringResults.Verify(r.Status == RefTestStatus.Completed,
                r.Percentage, r.ScoringPolicy, r.Passed, r.CompletionId, r.AnswerScore, r.AnswerTotal),
            r.Language, r.Duration, r.ScoringPolicy?.Rules.PassingPercentage)).ToList();

        // Keep the report date and the subject used for delivery deduplication stable across retries.
        var store = receipts ?? throw new InvalidOperationException("Report delivery storage unavailable.");
        await store.DispatchAsync(job, payload.RecipientEmails,
            // A prior handoff may have outlasted an operator update. Recheck before rendering
            // any attachment for this destination as well as inside the final provider callback.
            async (recipient, check, ct) => await CanDeliverAsync(ct) &&
                await reportService.SendReportAsync(refTests, [recipient], job.CreatedAt, ct,
                    check, payload.Formats ?? ReportFormats.Both),
            (_, ct) => CanDeliverAsync(ct), cancellationToken);
        if (stale)
            throw Quarantine();

        LegacyReportPayloadException Quarantine() =>
            new($"Report job {job.Id} could not be verified and must be regenerated");
    }
}
