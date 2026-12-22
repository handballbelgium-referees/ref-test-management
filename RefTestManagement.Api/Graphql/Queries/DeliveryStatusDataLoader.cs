using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Queries;

public sealed record DeliveryState(string Invitation, string Result);

public static class DeliveryStatusDataLoader
{
    [DataLoader]
    public static async Task<IReadOnlyDictionary<Guid, DeliveryState>> GetDeliveryById(
        IReadOnlyList<Guid> ids, IDbContextFactory<RefTestManagementContext> factory, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var tests = await db.RefTests.AsNoTracking().Where(t => ids.Contains(t.Id))
            .Select(t => new { t.Id, t.InvitationSentAt, t.ResultsSentAt, t.InvitationDispatchJobId })
            .ToListAsync(ct);
        // Only project metadata. Job payloads and provider errors must never reach the API.
        var jobs = await db.Jobs.AsNoTracking()
            .Where(j => j.RefTestId.HasValue && ids.Contains(j.RefTestId.Value)
                && (j.JobType == JobType.InvitationEmail || j.JobType == JobType.ResultEmail))
            .Select(j => new { j.Id, j.RefTestId, j.JobType, j.CreatedAt, j.Status })
            .ToListAsync(ct);
        var latest = jobs.GroupBy(x => (x.RefTestId!.Value, x.JobType))
            .ToDictionary(x => x.Key, x => x.OrderByDescending(j => j.CreatedAt)
                .ThenByDescending(j => j.Status is JobStatus.Pending or JobStatus.Processing).First());
        string Resolve(Guid id, JobType type, DateTime? accepted, Guid? reservation)
        {
            if (!latest.TryGetValue((id, type), out var job))
                return accepted.HasValue ? "accepted" : "unknown";
            if (reservation == job.Id && job.Status != JobStatus.Processing) return "unknown";
            return State(job.Status, accepted >= job.CreatedAt);
        }
        return tests.ToDictionary(t => t.Id, t => new DeliveryState(
            Resolve(t.Id, JobType.InvitationEmail, t.InvitationSentAt, t.InvitationDispatchJobId),
            Resolve(t.Id, JobType.ResultEmail, t.ResultsSentAt, t.InvitationDispatchJobId)));
    }

    internal static string State(JobStatus status, bool accepted) => status switch
    {
        JobStatus.Pending => "queued",
        JobStatus.Processing => "processing",
        JobStatus.Cancelled or JobStatus.Failed when accepted => "unknown",
        JobStatus.Cancelled => "cancelled",
        JobStatus.Failed => "failed",
        JobStatus.Completed when accepted => "accepted",
        _ => "unknown"
    };
}
