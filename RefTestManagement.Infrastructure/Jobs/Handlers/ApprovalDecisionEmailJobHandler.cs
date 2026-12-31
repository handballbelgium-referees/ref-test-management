using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Jobs;

/// <summary>
/// Tells the creator whether their RefTests were approved or rejected.
/// </summary>
public sealed class ApprovalDecisionEmailJobHandler(
    IEmailService emailService,
    RefTestManagementContext context,
    RefTestExpirationConfiguration expiration,
    ILogger<ApprovalDecisionEmailJobHandler> logger,
    FeatureAccess features,
    MailDispatchReceiptStore receipts,
    TimeProvider? timeProvider = null) : IJobHandler
{
    private DateTime Now => (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    public async Task HandleAsync(Job job, CancellationToken cancellationToken)
    {
        var payload = JobPayload.Deserialize<ApprovalDecisionEmailPayload>(job, logger);

        // A rejection can be superseded by a later approval before this job runs.
        var decided = payload.IsApproved
            ? context.RefTests.Where(rt => rt.Status == RefTestStatus.Pending || rt.Status == RefTestStatus.InProgress ||
                                            rt.Status == RefTestStatus.Completed || rt.Status == RefTestStatus.Expired)
            : context.RefTests.Where(rt => rt.Status == RefTestStatus.Rejected);
        var source = new ApprovalEmailItems(decided, payload.RefTests, payload.CreatorEmail,
            expiration.ExpirationIfNotStarted);
        var items = await source.LoadAsync(cancellationToken);
        if (items.Count == 0)
        {
            job.RetireDelivery(JobDisposition.Obsolete, Now);
            return;
        }
        if (!await FeatureDispatchPolicy.AllowAsync(job, features, Now, cancellationToken))
            return;

        var delivered = await receipts.DispatchAsync(job, [payload.CreatorEmail],
            (address, finalCheck, ct) => emailService.SendApprovalDecisionAsync(
                payload.CreatorName,
                address,
                payload.ApproverName,
                payload.IsApproved,
                // Free text for a group could identify a participant who has since withdrawn.
                items.Count == payload.RefTests.Count ? payload.RejectionReason : null,
                payload.TitleValue,
                items,
                finalCheck, ct),
            async (_, ct) => items.SequenceEqual(await source.LoadAsync(ct))
                && await FeatureDispatchPolicy.AllowAsync(job, features, Now, ct),
            cancellationToken);
        if (!delivered)
            return;

        ServiceLoggerMessages.LogApprovalDecisionEmailSent(
            logger,
            payload.IsApproved ? "approved" : "rejected",
            LogRedaction.MaskEmail(payload.CreatorEmail),
            items.Count);
    }
}

/// <summary>Reloads current approval rows in queued order, ignoring stale participant and schedule snapshots.</summary>
public sealed class ApprovalEmailItems(
    IQueryable<RefTest> attempts,
    IReadOnlyList<ApprovalNotificationRefTestItem> requested,
    string creatorEmail,
    TimeSpan defaultValidity)
{
    public async Task<List<(string FullName, string Email, RefTestWindow Window)>> LoadAsync(
        CancellationToken cancellationToken)
    {
        var ids = requested.Select(item => item.Id).Distinct().ToArray();
        var rows = await attempts.AsNoTracking()
            .Where(rt => ids.Contains(rt.Id) && !rt.IsAnonymized)
            .Select(rt => new
            {
                rt.Id, rt.FirstName, rt.LastName, rt.Email, rt.CreatorEmail,
                rt.CreatedAt, rt.ScheduledAt, rt.StartBeforeUtc, rt.ScheduleTimeZoneId
            })
            .ToDictionaryAsync(rt => rt.Id, cancellationToken);

        var items = new List<(string FullName, string Email, RefTestWindow Window)>();
        foreach (var id in ids)
        {
            if (rows.TryGetValue(id, out var row) && string.Equals(row.CreatorEmail, creatorEmail, StringComparison.Ordinal))
                items.Add(($"{row.FirstName} {row.LastName}", row.Email,
                    RefTestWindow.From(row.CreatedAt, row.ScheduledAt, row.StartBeforeUtc,
                        row.ScheduleTimeZoneId, defaultValidity)));
        }

        return items;
    }
}
