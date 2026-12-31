using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Handball.Belgium.RefTestManagement.Security;

namespace Handball.Belgium.RefTestManagement.Hosting.BackgroundServices.JobHandlers;

/// <summary>
/// Notifies users with the approve permission in the configured identity provider (Auth0 API audience
/// or Keycloak client roles) when RefTests are waiting on them.
/// </summary>
public sealed class ApprovalNotificationEmailJobHandler(
    IIdentityUserDirectory userDirectory,
    IEmailService emailService,
    EmailConfiguration emailConfig,
    RefTestManagementContext context,
    RefTestExpirationConfiguration expiration,
    ILogger<ApprovalNotificationEmailJobHandler> logger) : IJobHandler
{
    public async Task HandleAsync(Job job, CancellationToken cancellationToken)
    {
        var payload = JobPayload.Deserialize<ApprovalNotificationEmailPayload>(job, logger);

        var approvers = await userDirectory.GetUsersWithPermissionAsync(
            Permissions.RefTests.Approve, cancellationToken);

        if (approvers.Count == 0)
        {
            logger.LogWarning(
                "No approvers found for permission '{Permission}' — approval notification email not sent",
                Permissions.RefTests.Approve);
            return;
        }

        // One approver's failed send must not stop the rest. The job retries after all sends are
        // attempted; the provider's idempotency key keeps already-delivered messages from repeating.
        var failures = new List<Exception>();
        var attempted = 0;
        var refTestCount = 0;
        var source = new ApprovalEmailItems(
            context.RefTests.Where(rt => rt.Status == RefTestStatus.PendingApproval),
            payload.RefTests, payload.CreatorEmail, expiration.ExpirationIfNotStarted);
        foreach (var approver in approvers)
        {
            // A participant can withdraw or a decision can be recorded during the previous send.
            var items = await source.LoadAsync(cancellationToken);
            if (items.Count == 0)
                break;

            attempted++;
            refTestCount = Math.Max(refTestCount, items.Count);
            try
            {
                var delivered = await emailService.SendApprovalNotificationAsync(
                    approver.Name,
                    approver.Email,
                    payload.CreatorName,
                    payload.TitleValue,
                    items,
                    emailConfig.BaseUrl,
                    async ct => items.SequenceEqual(await source.LoadAsync(ct)),
                    cancellationToken);
                if (!delivered)
                {
                    // Rebuild the remaining batch without consuming a retry or changing the provider key.
                    job.DeferUntil(job.ExecuteAfter);
                    break;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                failures.Add(ex);
            }
        }

        if (failures.Count > 0)
        {
            throw new InvalidOperationException(
                $"Approval notification failed for {failures.Count} of {attempted} approvers; the job will retry.",
                new AggregateException(failures));
        }

        if (attempted > 0 && job.Status == JobStatus.Processing)
            ServiceLoggerMessages.LogApprovalNotificationSent(logger, attempted, refTestCount);
    }
}
