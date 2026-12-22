using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Persistence;

public static class SubmissionStore
{
    /// <summary>
    /// Offline operations recovery after investigating a terminal failure. A reviewed job
    /// version grants one new retry budget. Never expose this to participant requests.
    /// </summary>
    public static async Task<bool> RecoverFailedAsync(RefTestManagementContext db, Guid id, long failedVersion,
        CancellationToken ct)
    {
        var failed = await db.Jobs.AsNoTracking().SingleOrDefaultAsync(j => j.Id == id &&
            j.Version == failedVersion && j.JobType == JobType.RefTestExpiration && j.Status == JobStatus.Failed, ct);
        if (failed == null) return false;
        var payload = JsonSerializer.Deserialize<RefTestExpirationPayload>(failed.Payload, JsonSerializerOptions.Web);
        if (payload?.ObservedVersion is not > 0 || payload.Action != RefTestExpirationAction.AutoComplete ||
            payload.RefTestId != failed.RefTestId) return false;

        var key = Job.ExpirationKey(payload.RefTestId, payload.ObservedVersion.Value, (int)payload.Action);
        return await db.Jobs.Where(j => j.Id == id && j.Version == failedVersion && j.Status == JobStatus.Failed &&
                db.RefTests.Any(t => t.Id == payload.RefTestId && t.PendingSubmissionId == id &&
                    t.Status == RefTestStatus.InProgress && !t.IsAnonymized))
            .ExecuteUpdateAsync(set => set
                .SetProperty(j => j.Status, JobStatus.Pending)
                .SetProperty(j => j.ActiveExpirationKey, key)
                .SetProperty(j => j.Attempts, 0)
                .SetProperty(j => j.CompletedAt, (DateTime?)null)
                .SetProperty(j => j.Version, j => j.Version + 1), ct) == 1;
    }

    public static async Task<Job> ReserveAsync(RefTestManagementContext db, RefTest test,
        IReadOnlyList<string> answers, string? language, TimeProvider clock, TimeSpan lease, CancellationToken ct)
    {
        // The version interceptor advances the modified row once. A single SaveChanges
        // transaction inserts the already claimed job and freezes the answers or does neither.
        var payload = new RefTestExpirationPayload(test.Id, RefTestExpirationAction.AutoComplete,
            checked(test.Version + 1));
        var json = JsonSerializer.Serialize(payload, JsonSerializerOptions.Web);
        var now = clock.GetUtcNow().UtcDateTime;
        var job = Job.CreateExpiration(test.Id, payload.ObservedVersion!.Value, (int)payload.Action, json, now: now);
        test.Submit(job.Id, answers, language, now);
        job.MarkAsProcessing(lease, now);
        db.Jobs.Add(job);
        await db.Database.CreateExecutionStrategy().ExecuteInTransactionAsync(
            token => db.SaveChangesAsync(acceptAllChangesOnSuccess: false, token),
            token => db.RefTests.AnyAsync(t => t.Id == test.Id && t.PendingSubmissionId == job.Id, token), ct);
        db.ChangeTracker.AcceptAllChanges();
        db.Entry(job).State = EntityState.Detached;
        return job;
    }
}
