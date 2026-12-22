using System.Text.Json;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Persistence;

/// <summary>
/// EF Core unit of work over one <see cref="RefTestManagementContext"/>. Jobs are staged through
/// <see cref="IJobEnqueueService"/> on the same context with <c>saveChanges: false</c>, so they
/// commit in the same transaction as the RefTests.
/// </summary>
public sealed class EfRefTestUnitOfWork(RefTestManagementContext context, IJobEnqueueService jobEnqueueService)
    : IRefTestUnitOfWork
{
    public async Task<IReadOnlyList<RefTest>> GetRefTestsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) =>
        await context.RefTests.Where(refTest => ids.Contains(refTest.Id)).ToListAsync(cancellationToken);

    public void AddRefTests(IEnumerable<RefTest> refTests) => context.RefTests.AddRange(refTests);

    public async Task<RefTest?> RevertRefTestAsync(RefTest refTest, CancellationToken cancellationToken)
    {
        // Detaching drops the in-memory changes; the domain events they raised must go too, or the
        // audit interceptor would record a transition that was never saved.
        refTest.ClearDomainEvents();
        context.Entry(refTest).State = EntityState.Detached;
        return await context.RefTests.FirstOrDefaultAsync(candidate => candidate.Id == refTest.Id, cancellationToken);
    }

    public async Task<RefTest?> DiscardChangesAsync(RefTest refTest, CancellationToken cancellationToken)
    {
        var refTestId = refTest.Id;
        var changedEntries = context.ChangeTracker.Entries()
            .Where(entry => entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted)
            .ToList();

        try
        {
            foreach (var entry in changedEntries)
            {
                if (entry.State == EntityState.Added)
                    entry.State = EntityState.Detached;
                else
                    await entry.ReloadAsync(cancellationToken);
            }
        }
        finally
        {
            // Domain events are transient and are not restored by EF's ReloadAsync.
            refTest.ClearDomainEvents();
        }

        // Reload does not restore RefTest's transient IssuedToken. Detach it and query a clean
        // aggregate so a failed token rotation cannot leak into a later item in this batch.
        context.Entry(refTest).State = EntityState.Detached;
        return await context.RefTests.FirstOrDefaultAsync(candidate => candidate.Id == refTestId, cancellationToken);
    }

    private const string LegacyHold = "Legacy delivery needs review";

    // Cancel clears the payload. Resolve the original schedule before retiring any jobs.
    internal static async Task RecoverResultScheduleAsync(
        RefTestManagementContext db, RefTest test, CancellationToken ct)
    {
        if (test.ResultScheduleKnown || test.Status != RefTestStatus.Completed ||
            test.IsAnonymized || test.ResultsSentAt.HasValue) return;

        var history = await db.Jobs.AsNoTracking().Where(j => j.JobType == JobType.ResultEmail
                && (j.RefTestId == test.Id || j.RefTestId == null)
                && (j.Status == JobStatus.Pending || j.Status == JobStatus.Processing || j.Status == JobStatus.Failed))
            .Select(j => new { j.Payload, j.ExecuteAfter, j.Status }).ToListAsync(ct);
        DateTime? due = null;
        foreach (var job in history)
        {
            var payload = JsonSerializer.Deserialize<ResultEmailPayload>(job.Payload, JsonSerializerOptions.Web);
            if (payload?.RefTestId != test.Id || payload.Origin == DeliveryOrigin.Manual) continue;
            if (payload.Completion == null || payload.Origin != DeliveryOrigin.Automatic) return;
            if (!payload.MatchesCompletion(test.CompletedAt)) continue;
            if (job.Status == JobStatus.Failed || payload.PreviousAcceptance.HasValue ||
                job.ExecuteAfter < test.CompletedAt || (due.HasValue && due != job.ExecuteAfter)) return;
            due = job.ExecuteAfter;
        }
        if (due.HasValue) test.RecordResultSchedule(due.Value);
    }

    public async Task<bool> ReconcileDeliveryAsync(RefTest test, bool invitation, bool disable, CancellationToken ct)
    {
        if (!invitation) await RecoverResultScheduleAsync(context, test, ct);
        var kind = invitation ? JobType.InvitationEmail : JobType.ResultEmail;
        var jobs = await context.Jobs.Where(x => x.JobType == kind && (x.RefTestId == test.Id || x.RefTestId == null)
            && (x.Status == JobStatus.Pending || x.Status == JobStatus.Processing
                || (invitation && x.Status == JobStatus.Failed && x.ErrorMessage == LegacyHold))).ToListAsync(ct);
        var live = false;
        foreach (var job in jobs)
        {
            DeliveryOrigin origin;
            bool current;
            if (invitation)
            {
                var payload = JsonSerializer.Deserialize<InvitationEmailPayload>(job.Payload, JsonSerializerOptions.Web);
                if (payload?.RefTestId != test.Id) continue;
                current = payload.TokenHash == test.Token;
                origin = payload.Origin;
            }
            else
            {
                var payload = JsonSerializer.Deserialize<ResultEmailPayload>(job.Payload, JsonSerializerOptions.Web);
                if (payload?.RefTestId != test.Id) continue;
                current = payload.MatchesCompletion(test.CompletedAt) && payload.MatchesPriorDelivery(test.ResultsSentAt);
                origin = payload.Origin;
            }

            if (origin is not (DeliveryOrigin.Automatic or DeliveryOrigin.Manual))
            {
                if (job.Status != JobStatus.Failed) job.MarkAsPermanentlyFailed(LegacyHold);
                // A settings toggle cannot authorize a held invitation.
                if (invitation) live = true;
                continue;
            }
            if (!invitation && current && origin == DeliveryOrigin.Automatic &&
                test.AutomaticResultDueAt != job.ExecuteAfter)
            {
                job.MarkAsPermanentlyFailed("Result schedule needs review");
                continue;
            }
            if (!current || (disable && origin == DeliveryOrigin.Automatic))
                job.Cancel("Delivery superseded");
            else
                live = true;
        }
        return live;
    }

    public async Task<InvitationIntent?> CancelInvitationsAsync(Guid id, string previousToken, CancellationToken cancellationToken)
    {
        var jobs = await context.Jobs
            .Where(x => x.JobType == JobType.InvitationEmail && (x.RefTestId == id || x.RefTestId == null)
                && (x.Status == JobStatus.Pending || x.Status == JobStatus.Processing))
            .OrderBy(x => x.ExecuteAfter).ToListAsync(cancellationToken);
        InvitationIntent? due = null;
        string? recipient = null;
        foreach (var job in jobs)
        {
            var payload = JsonSerializer.Deserialize<InvitationEmailPayload>(job.Payload, JsonSerializerOptions.Web);
            if (payload?.RefTestId != id) continue;
            if (payload.Origin is not (DeliveryOrigin.Automatic or DeliveryOrigin.Manual))
            {
                job.MarkAsPermanentlyFailed(LegacyHold);
                continue;
            }
            if (payload.TokenHash == previousToken)
            {
                if (due != null && (due.Due != job.ExecuteAfter ||
                    !string.Equals(recipient, payload.Email.Trim(), StringComparison.OrdinalIgnoreCase)))
                    throw new InvalidRefTestStatusException("Conflicting invitations require review.");
                recipient = payload.Email.Trim();
                if (due == null || payload.Origin == DeliveryOrigin.Manual)
                    due = new InvitationIntent(job.ExecuteAfter, payload.Origin);
            }
            job.Cancel("Invitation replaced");
        }
        return due;
    }

    public Task CancelPendingJobsAsync(Guid refTestId, CancellationToken cancellationToken) =>
        jobEnqueueService.CancelPendingJobsForRefTestAsync(
            refTestId, saveChanges: false, unitOfWorkContext: context, cancellationToken: cancellationToken);

    public Task CancelPendingResultEmailsAsync(Guid refTestId, CancellationToken cancellationToken) =>
        jobEnqueueService.CancelPendingResultEmailsAsync(
            refTestId, saveChanges: false, unitOfWorkContext: context, cancellationToken: cancellationToken);

    public Task StageApprovalDecisionEmailAsync(ApprovalDecisionEmailPayload payload, CancellationToken cancellationToken) =>
        jobEnqueueService.EnqueueApprovalDecisionEmailAsync(
            payload,
            saveChanges: false,
            unitOfWorkContext: context,
            cancellationToken: cancellationToken);

    public Task StageResultEmailAsync(ResultEmailPayload payload, DateTime? executeAfter, CancellationToken cancellationToken) =>
        jobEnqueueService.EnqueueResultEmailAsync(
            payload,
            executeAfter,
            saveChanges: false,
            unitOfWorkContext: context,
            cancellationToken: cancellationToken);

    public async Task ClearPersonalDataExportRequestsAsync(string email, CancellationToken cancellationToken)
    {
        var normalizedEmail = email.Trim().ToUpperInvariant();
        var requests = await context.PersonalDataExportRequests
            .Where(request => request.Email.Trim().ToUpper() == normalizedEmail)
            .ToListAsync(cancellationToken);
        foreach (var request in requests)
            request.ClearForPrivacyErasure();
    }

    public Task StageInvitationEmailAsync(RefTest refTest, DateTime? executeAfter, CancellationToken cancellationToken, DeliveryOrigin origin = DeliveryOrigin.Automatic) =>
        jobEnqueueService.EnqueueInvitationEmailAsync(
            refTest, origin,
            executeAfter: executeAfter,
            saveChanges: false,
            unitOfWorkContext: context,
            cancellationToken: cancellationToken);

    public Task StageApprovalNotificationAsync(ApprovalNotificationEmailPayload payload, CancellationToken cancellationToken) =>
        jobEnqueueService.EnqueueApprovalNotificationAsync(
            payload,
            saveChanges: false,
            unitOfWorkContext: context,
            cancellationToken: cancellationToken);

    public Action BeginJobStaging()
    {
        var trackedJobIds = context.Jobs.Local.Select(job => job.Id).ToHashSet();
        return () =>
        {
            foreach (var job in context.Jobs.Local.Where(job => !trackedJobIds.Contains(job.Id)).ToList())
                context.Entry(job).State = EntityState.Detached;
        };
    }

    public Task SaveChangesAsync(CancellationToken cancellationToken) =>
        context.SaveChangesWithRetryAsync(cancellationToken);
}
