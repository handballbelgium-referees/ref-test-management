using System.Data;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.Privacy.Events;
using Handball.Belgium.RefTestManagement.Domain.Security;
using Handball.Belgium.RefTestManagement.Infrastructure.Queries;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Privacy;

public sealed class EfPersonalDataExportRequestCleanup(RefTestManagementContext context,
    BackgroundJobConfiguration? configuration = null)
    : IPersonalDataExportRequestCleanup
{
    private const int BatchSize = 500;

    private static readonly JsonSerializerOptions JobPayloadOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    public async Task<int> ClearExpiredChallengesAsync(DateTime now, CancellationToken cancellationToken)
    {
        try
        {
            var terminalDeliveryRequestIds = await GetTerminalDeliveryRequestIdsAsync(cancellationToken);
            var candidates = await context.PersonalDataExportRequests
                .Where(PersonalDataExportRequestCleanupQueries.IsDueForCleanup(now, terminalDeliveryRequestIds, configuration))
                .OrderBy(request => request.ExpiresAt)
                .ThenBy(request => request.Id)
                .Take(BatchSize)
                .ToListAsync(cancellationToken);
            if (candidates.Count == 0) return 0;

            // Selection is only a hint. A duplicate job, a new lease or a hold may have won since.
            var ids = candidates.Select(r => r.Id).ToArray();
            var staged = false;
            return await context.Database.CreateExecutionStrategy().ExecuteAsync(cancellationToken, async token =>
            {
                if (staged) throw new InvalidOperationException("Export cleanup must be reselected.");
                await using var tx = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
                var terminal = candidates.Any(r => r.VerifiedAt != null)
                    ? await GetTerminalDeliveryRequestIdsAsync(token)
                    : [];
                var versions = await context.PersonalDataExportRequests
                    .Where(r => ids.Contains(r.Id))
                    .Where(PersonalDataExportRequestCleanupQueries.IsDueForCleanup(now, terminal, configuration))
                    .Select(r => new { r.Id, r.Version })
                    .ToDictionaryAsync(r => r.Id, r => r.Version, token);
                var due = candidates.Where(r => versions.TryGetValue(r.Id, out var version) && r.Version == version).ToArray();

                // Preserve the verified obligation before any terminal failure can erase its recipient.
                staged = true;
                var addresses = due.Where(r => r.VerifiedAt != null)
                    .Select(r => PrivacyWithdrawalChallenge.NormalizeEmail(r.Email))
                    .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
                foreach (var address in addresses)
                    await MailboxReviewService.StageAsync(context, address, now, token);

                var expired = due.Where(r => r.Email.Length > 0)
                    .Select(r => PrivacyWithdrawalChallenge.NormalizeEmail(r.Email))
                    .Distinct(StringComparer.Ordinal).ToArray();
                var changed = 0;
                foreach (var request in due)
                {
                    if (request.VerifiedAt is null)
                    {
                        if (request.ClearExpiredChallenge(now)) changed++;
                        continue;
                    }

                    // A worker can disappear after provider handoff. Record the unknown outcome
                    // before allocating the follow-up's audit version in this same transaction.
                    if (!request.HeldAtUtc.HasValue)
                    {
                        if (!request.MarkPersonalDataExportDeliveryFailed(now,
                                PersonalDataExportDeliveryFailureCode.DeliveryOutcomeUnknown, isTerminal: true))
                            continue;
                        await MailboxPrivacyCleanup.StageExportFollowUpAsync(context, request, token);
                    }
                    changed++;
                }

                if (changed > 0)
                {
                    await context.SaveChangesAsync(token);
                    foreach (var address in expired)
                        await MailboxReviewMaintenance.RemoveOrphanAsync(context, TokenService.HashBytes(address), now, token);
                    if (context.ChangeTracker.HasChanges()) await context.SaveChangesAsync(token);
                }
                await tx.CommitAsync(token);
                return changed;
            });
        }
        catch
        {
            context.ChangeTracker.Clear();
            throw;
        }
    }

    public async Task<Guid[]> GetTerminalDeliveryRequestIdsAsync(CancellationToken cancellationToken)
    {
        var deliveryJobs = await context.Jobs
            .AsNoTracking()
            .Where(job => job.JobType == JobType.PersonalDataExportDeliveryEmail
                          && (job.Status == JobStatus.Failed
                              || job.Status == JobStatus.Pending
                              || job.Status == JobStatus.Processing))
            .Select(job => new { job.Status, job.Payload })
            .ToListAsync(cancellationToken);

        var terminalDeliveryRequestIds = new HashSet<Guid>();
        var activeDeliveryRequestIds = new HashSet<Guid>();
        foreach (var deliveryJob in deliveryJobs)
        {
            try
            {
                var delivery = JsonSerializer.Deserialize<PersonalDataExportDeliveryEmailPayload>(
                    deliveryJob.Payload,
                    JobPayloadOptions);
                if (delivery is null)
                    continue;

                if (deliveryJob.Status == JobStatus.Failed)
                    terminalDeliveryRequestIds.Add(delivery.RequestId);
                else
                    activeDeliveryRequestIds.Add(delivery.RequestId);
            }
            catch (JsonException)
            {
                // An unreadable job cannot be associated with a request.
            }
        }

        terminalDeliveryRequestIds.ExceptWith(activeDeliveryRequestIds);
        return terminalDeliveryRequestIds.ToArray();
    }
}
