using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Settings;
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
    ILogger<ApprovalNotificationEmailJobHandler> logger,
    FeatureAccess features,
    MailDispatchReceiptStore receipts,
    TimeProvider? timeProvider = null) : IJobHandler
{
    private DateTime Now => (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    public async Task HandleAsync(Job job, CancellationToken cancellationToken)
    {
        var payload = JobPayload.Deserialize<ApprovalNotificationEmailPayload>(job, logger);

        var source = new ApprovalEmailItems(
            context.RefTests.Where(rt => rt.Status == RefTestStatus.PendingApproval),
            payload.RefTests, payload.CreatorEmail, expiration.ExpirationIfNotStarted);
        if ((await source.LoadAsync(cancellationToken)).Count == 0)
        {
            job.RetireDelivery(JobDisposition.Obsolete, Now);
            return;
        }
        if (!await FeatureDispatchPolicy.AllowAsync(job, features, Now, cancellationToken))
            return;

        var approvers = (await userDirectory.GetUsersWithPermissionAsync(
            Permissions.RefTests.Approve, cancellationToken))
            .DistinctBy(a => a.Email.Trim(), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(a => a.Email.Trim(), StringComparer.OrdinalIgnoreCase);
        if (approvers.Count == 0)
            logger.LogWarning("No approvers found for permission '{Permission}'", Permissions.RefTests.Approve);

        var attempted = 0;
        var refTestCount = 0;
        async Task<bool> SendAsync(string address, Func<CancellationToken, Task<bool>> finalCheck, CancellationToken ct)
        {
            // A participant can withdraw or a decision can be recorded during the previous send.
            var items = await source.LoadAsync(ct);
            if (items.Count == 0)
            {
                job.RetireDelivery(JobDisposition.Obsolete, Now);
                return false;
            }

            attempted++;
            refTestCount = Math.Max(refTestCount, items.Count);
            return await emailService.SendApprovalNotificationAsync(
                approvers[address].Name, address, payload.CreatorName, payload.TitleValue, items, emailConfig.BaseUrl,
                async token =>
                {
                    var current = await userDirectory.GetUsersWithPermissionAsync(Permissions.RefTests.Approve, token);
                    return current.Any(a => string.Equals(address, a.Email.Trim(), StringComparison.OrdinalIgnoreCase))
                        && items.SequenceEqual(await source.LoadAsync(token))
                        && await finalCheck(token);
                }, ct);
        }

        var delivered = await receipts.DispatchAsync(job, approvers.Keys, SendAsync,
            (_, ct) => FeatureDispatchPolicy.AllowAsync(job, features, Now, ct), cancellationToken);
        if (delivered && attempted > 0)
            ServiceLoggerMessages.LogApprovalNotificationSent(logger, attempted, refTestCount);
    }
}
