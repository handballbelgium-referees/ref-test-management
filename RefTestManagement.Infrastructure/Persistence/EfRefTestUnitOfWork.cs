using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.Events;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Persistence;

/// <summary>
/// EF Core unit of work over one <see cref="RefTestManagementContext"/>. Jobs are staged through
/// <see cref="IJobEnqueueService"/> on the same context with <c>saveChanges: false</c>, so they
/// commit in the same transaction as the RefTests.
/// </summary>
public sealed class EfRefTestUnitOfWork(RefTestManagementContext context, IJobEnqueueService jobEnqueueService,
    TimeProvider? clock = null)
    : IRefTestUnitOfWork, IResultDeliveryTiming, IGroupRosterAdmission
{
    private EfGroupRosterAdmission? _admission;

    public Task PrepareGroupRosterAsync(GroupRosterSelection selection, Func<CancellationToken, Task> reauthorize,
        CancellationToken ct) =>
        (_admission ??= new(context, clock ?? TimeProvider.System)).PrepareAsync(selection, reauthorize, ct);

    public int DelayMinutes => jobEnqueueService.ResultDelayMinutes;
    public Task<int> GetDelayMinutesAsync(CancellationToken ct) => jobEnqueueService.GetResultDelayMinutesAsync(ct);

    public async Task<bool> IsScheduledAsync(ResultDeliveryIntent intent, CancellationToken ct)
    {
        var jobs = await context.Jobs.AsNoTracking().Where(j => j.RefTestId == intent.RefTestId &&
            j.JobType == JobType.ResultEmail && (j.Status == JobStatus.Pending || j.Status == JobStatus.Processing))
            .Select(j => j.Payload).ToListAsync(ct);
        foreach (var json in jobs)
        {
            if (string.IsNullOrWhiteSpace(json))
                continue;
            try
            {
                var payload = JsonSerializer.Deserialize<ResultEmailPayload>(json, JsonSerializerOptions.Web);
                if (payload is { Version: 2 } && payload.IntentId == intent.Id &&
                    payload.CompletionId == intent.CompletionKey && payload.Content == intent.Content)
                    return true;
            }
            catch (JsonException)
            {
                // A malformed payload will be quarantined and cannot satisfy this obligation.
            }
        }
        return false;
    }

    private readonly Dictionary<Guid, ExamSession> _sessionsByEntry = [];
    private readonly Dictionary<Guid, List<ResultDeliveryIntent>> _deliveries = [];
    private DateTime UtcNow => (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    public async Task<IReadOnlyList<RefTest>> GetRefTestsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken)
    {
        // Read guard revisions using only immutable links. Read all eligibility fields afterwards.
        var guards = from attempt in context.RefTests
                     join entry in context.ExamSessionEntries on attempt.ExamSessionEntryId equals entry.Id
                     join session in context.ExamSessions on entry.SessionId equals session.Id
                     where ids.Contains(attempt.Id)
                     select new { entry.Id, Session = session };
        foreach (var row in await guards.ToListAsync(cancellationToken))
            _sessionsByEntry[row.Id] = row.Session;

        return await context.RefTests.Where(refTest => ids.Contains(refTest.Id)).ToListAsync(cancellationToken);
    }

    public async Task<ExamSession?> GetPublicationSessionAsync(RefTest attempt, CancellationToken cancellationToken)
    {
        if (attempt.ExamSessionEntryId is not { } entryId)
            return null;

        if (!_sessionsByEntry.TryGetValue(entryId, out var session))
        {
            // Participant credentials can resolve an attempt before this unit of work is opened.
            session = await (from entry in context.ExamSessionEntries
                             join sitting in context.ExamSessions on entry.SessionId equals sitting.Id
                             where entry.Id == entryId
                             select sitting).SingleOrDefaultAsync(cancellationToken)
                ?? throw new InvalidRefTestStatusException("The exam session is unavailable.");
            _sessionsByEntry[entryId] = session;
        }

        // Recheck the version after the guard read without replacing a credential-bound attempt
        // with a different version. The guarded write catches any subsequent roster changes.
        var active = from entry in context.ExamSessionEntries
                     join test in context.RefTests on entry.Id equals test.ExamSessionEntryId
                     where entry.Id == entryId && entry.SessionId == session.Id &&
                           entry.Disposition == ExamEntryDisposition.Active && entry.Failure == null &&
                           test.Id == attempt.Id && test.Version == attempt.Version && !test.IsAnonymized
                     select entry.Id;
        if (!await active.AnyAsync(cancellationToken))
            throw new InvalidRefTestStatusException("The exam session entry is unavailable or has changed.");
        return session;
    }

    public async Task<SessionPublicationCycle> GetClosedCycleAsync(ExamSession session, CancellationToken cancellationToken) =>
        await context.SessionPublicationCycles.SingleOrDefaultAsync(cycle => cycle.SessionId == session.Id &&
            cycle.Cycle == session.PublicationCycle && cycle.ReopenedAtUtc == null, cancellationToken)
        ?? throw new RefTestScheduleConflictException();

    public async Task<IReadOnlyList<ResultDeliveryIntent>> GetResultDeliveriesAsync(Guid completionKey,
        CancellationToken cancellationToken)
    {
        if (!_deliveries.ContainsKey(completionKey))
            await PreloadDeliveriesAsync([completionKey], cancellationToken);
        return _deliveries[completionKey];
    }

    /// <summary>A whole sitting can have hundreds of queued scores. Load the tracked stages together once.</summary>
    internal async Task PreloadDeliveriesAsync(IEnumerable<Guid> keys, CancellationToken ct)
    {
        var missing = keys.Where(key => !_deliveries.ContainsKey(key)).ToHashSet();
        if (missing.Count == 0)
            return;

        await context.ResultDeliveryIntents.Where(intent => missing.Contains(intent.CompletionKey)).LoadAsync(ct);
        foreach (var key in missing)
            _deliveries.Add(key, []);
        foreach (var intent in context.ResultDeliveryIntents.Local)
            if (missing.Contains(intent.CompletionKey))
                _deliveries[intent.CompletionKey].Add(intent);
    }

    public Task StageResultDeliveryAsync(ResultDeliveryIntent intent, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (context.Entry(intent).State == EntityState.Detached)
        {
            context.ResultDeliveryIntents.Add(intent);
            if (_deliveries.TryGetValue(intent.CompletionKey, out var deliveries))
                deliveries.Add(intent);
        }
        return StageResultEmailAsync(ResultEmailPayloadFactory.For(intent), intent.DueAtUtc, cancellationToken);
    }

    public void AddRefTests(IEnumerable<RefTest> refTests) => context.RefTests.AddRange(refTests);

    /// <summary>Retrieve only the prospective defaults for a linked legacy reset.</summary>
    public async Task<ScoringPolicy?> GetSessionScoringPolicyAsync(Guid entryId, CancellationToken cancellationToken)
    {
        var settings = await (from entry in context.ExamSessionEntries
                              join session in context.ExamSessions on entry.SessionId equals session.Id
                              where entry.Id == entryId && entry.Disposition == ExamEntryDisposition.Active
                              select session.Settings).SingleOrDefaultAsync(cancellationToken);
        return settings?.ScoringPolicy;
    }

    /// <summary>Carry forward only an unsent request for the current link and schedule.</summary>
    public async Task<(InvitationIntent Intent, DateTime ExecuteAfter)?> GetPendingInvitationIntentAsync(
        RefTest attempt, CancellationToken cancellationToken)
    {
        if (attempt.InvitationSentAt.HasValue || attempt.ProtectedInvitationToken is null)
            return null;

        var candidates = await context.Jobs.AsNoTracking()
            .Where(j => j.JobType == JobType.InvitationEmail &&
                        (j.Status == JobStatus.Pending || j.Status == JobStatus.Processing) &&
                        (j.RefTestId == attempt.Id || j.RefTestId == null))
            .Select(j => new { j.Payload, j.Status, j.ExecuteAfter })
            .ToListAsync(cancellationToken);
        (InvitationIntent Intent, DateTime ExecuteAfter)? pending = null;
        foreach (var job in candidates)
        {
            InvitationEmailPayload? payload;
            try
            {
                payload = JsonSerializer.Deserialize<InvitationEmailPayload>(job.Payload, JsonSerializerOptions.Web);
            }
            catch (JsonException)
            {
                // Unreadable legacy jobs have no reliable binding and cannot authorize a replacement.
                continue;
            }
            if (payload is null || payload.RefTestId != attempt.Id || payload.TokenHash != attempt.Token ||
                payload.ScheduleRevision != attempt.ScheduleRevision ||
                (payload.Intent == null && attempt.ScheduleRevision.HasValue))
                continue;

            var intent = payload.Intent ?? InvitationIntent.Automatic;
            if (!Enum.IsDefined(intent) || (intent == InvitationIntent.Automatic && !attempt.SendInvitationsAutomatically))
                continue;
            if (job.Status == JobStatus.Processing)
                throw new RefTestScheduleConflictException();
            if (pending is null || intent == InvitationIntent.Manual)
                pending = (intent, job.ExecuteAfter);
        }
        return pending;
    }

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
            _deliveries.Clear();
            // Domain events are transient and are not restored by EF's ReloadAsync.
            foreach (var entity in changedEntries.Select(entry => entry.Entity).OfType<IHasDomainEvents>())
                entity.ClearDomainEvents();
            refTest.ClearDomainEvents();
        }

        // Reload does not restore RefTest's transient IssuedToken. Detach it and query a clean
        // aggregate so a failed token rotation cannot leak into a later item in this batch.
        context.Entry(refTest).State = EntityState.Detached;
        return await context.RefTests.FirstOrDefaultAsync(candidate => candidate.Id == refTestId, cancellationToken);
    }

    public async Task CancelPendingJobsAsync(Guid refTestId, CancellationToken cancellationToken)
    {
        await CancelResultDeliveriesAsync(refTestId, cancellationToken);
        await jobEnqueueService.CancelPendingJobsForRefTestAsync(
            refTestId, saveChanges: false, unitOfWorkContext: context, cancellationToken: cancellationToken);
    }

    public async Task CancelPendingResultEmailsAsync(Guid refTestId, CancellationToken cancellationToken)
    {
        await CancelResultDeliveriesAsync(refTestId, cancellationToken);
        await jobEnqueueService.CancelPendingResultEmailsAsync(
            refTestId, saveChanges: false, unitOfWorkContext: context, cancellationToken: cancellationToken);
    }

    private async Task CancelResultDeliveriesAsync(Guid refTestId, CancellationToken cancellationToken)
    {
        await context.ResultDeliveryIntents
            .Where(intent => intent.RefTestId == refTestId && intent.Status == ResultDeliveryStatus.Queued)
            .LoadAsync(cancellationToken);
        // Include jobs staged in this transaction and skip any already superseded or canceled.
        var now = UtcNow;
        foreach (var intent in context.ResultDeliveryIntents.Local)
            if (intent.RefTestId == refTestId && intent.Status == ResultDeliveryStatus.Queued)
                intent.Cancel(now);
    }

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

    public Task StageInvitationEmailAsync(RefTest refTest, DateTime? executeAfter, CancellationToken cancellationToken,
        InvitationIntent intent = InvitationIntent.Automatic) =>
        jobEnqueueService.EnqueueInvitationEmailAsync(
            refTest,
            executeAfter: executeAfter,
            saveChanges: false,
            unitOfWorkContext: context,
            intent: intent,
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

    public Task SaveChangesAsync(CancellationToken cancellationToken)
    {
        // This includes status changes, time extensions and changes to notification preferences.
        // A batch touches each affected sitting once, including when its roster is already locked.
        var modified = context.ChangeTracker.Entries<RefTest>()
            .Where(entry => entry.State is EntityState.Modified or EntityState.Deleted)
            .Select(entry => entry.Entity.ExamSessionEntryId).OfType<Guid>().ToArray();
        foreach (var entryId in modified)
        {
            if (!_sessionsByEntry.TryGetValue(entryId, out var session))
                throw new InvalidOperationException("The session publication guard was not loaded before the write.");
            if (context.Entry(session).Property(s => s.PublicationRevision).OriginalValue == session.PublicationRevision)
                session.TouchPublication(UtcNow);
        }
        return _admission is null
            ? context.SaveChangesWithRetryAsync(cancellationToken)
            : _admission.CommitAsync(cancellationToken);
    }
}
