using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Services;

/// <summary>
/// Service for enqueuing background jobs.
/// </summary>
/// <remarks>
/// The <c>Jobs</c> table is an outbox: a job row is the durable record that some side effect still
/// owes to happen. Every enqueue method therefore takes a <c>saveChanges</c> flag.
/// <para>
/// The default (<c>true</c>) writes the job immediately, which is right for callers that are not
/// also writing an entity in the same request. Callers that persist an entity whose existence only
/// makes sense together with its job — creating a RefTest that owes an invitation, approving one
/// that owes a decision email — must pass <c>false</c> and let their own
/// <see cref="RefTestManagementContext.SaveChangesWithRetryAsync"/> commit the entity and the job
/// in a single transaction. Otherwise a failure between the two writes leaves a persisted RefTest
/// whose invitation is never sent.
/// </para>
/// <para>
/// Callers that need the job staged into some other unit of work can pass that
/// <see cref="RefTestManagementContext"/> explicitly; otherwise the service uses its injected
/// scoped context.
/// </para>
/// </remarks>
public interface IJobEnqueueService
{
    int ResultDelayMinutes => 0;
    Task<int> GetResultDelayMinutesAsync(CancellationToken ct) => Task.FromResult(ResultDelayMinutes);

    Task EnqueueInvitationEmailAsync(RefTest refTest, DateTime? executeAfter = null,
        bool saveChanges = true,
        IJobPersistenceContext? unitOfWorkContext = null,
        InvitationIntent intent = InvitationIntent.Automatic,
        CancellationToken cancellationToken = default);

    Task EnqueueResultEmailAsync(ResultEmailPayload payload, DateTime? executeAfter = null,
        bool saveChanges = true,
        IJobPersistenceContext? unitOfWorkContext = null,
        CancellationToken cancellationToken = default);

    Task EnqueueReportEmailAsync(ReportEmailPayload payload, DateTime? executeAfter = null,
        bool saveChanges = true,
        IJobPersistenceContext? unitOfWorkContext = null,
        CancellationToken cancellationToken = default);

    Task EnqueueRefTestExpirationAsync(RefTestExpirationPayload payload, DateTime? executeAfter = null,
        bool saveChanges = true,
        IJobPersistenceContext? unitOfWorkContext = null,
        CancellationToken cancellationToken = default);

    Task EnqueueApprovalNotificationAsync(ApprovalNotificationEmailPayload payload,
        bool saveChanges = true,
        IJobPersistenceContext? unitOfWorkContext = null,
        CancellationToken cancellationToken = default);

    Task EnqueueApprovalDecisionEmailAsync(ApprovalDecisionEmailPayload payload,
        bool saveChanges = true,
        IJobPersistenceContext? unitOfWorkContext = null,
        CancellationToken cancellationToken = default);

    Task EnqueuePersonalDataExportChallengeEmailAsync(PersonalDataExportChallengeEmailPayload payload,
        bool saveChanges = true,
        IJobPersistenceContext? unitOfWorkContext = null,
        CancellationToken cancellationToken = default);

    Task EnqueuePersonalDataExportDeliveryEmailAsync(PersonalDataExportDeliveryEmailPayload payload,
        bool saveChanges = true,
        IJobPersistenceContext? unitOfWorkContext = null,
        CancellationToken cancellationToken = default);

    Task EnqueuePrivacyWithdrawalChallengeEmailAsync(PrivacyWithdrawalChallengeEmailPayload payload,
        bool saveChanges = true,
        IJobPersistenceContext? unitOfWorkContext = null,
        CancellationToken cancellationToken = default);

    Task<Guid> EnqueuePrivacyWithdrawalBatchAsync(PrivacyWithdrawalBatchPayload payload,
        bool saveChanges = true,
        IJobPersistenceContext? unitOfWorkContext = null,
        CancellationToken cancellationToken = default);

    Task CancelPendingJobsForRefTestAsync(Guid refTestId,
        bool saveChanges = true, IJobPersistenceContext? unitOfWorkContext = null,
        CancellationToken cancellationToken = default);

    Task CancelPendingResultEmailsAsync(Guid refTestId,
        bool saveChanges = true, IJobPersistenceContext? unitOfWorkContext = null,
        CancellationToken cancellationToken = default);
}

public class JobEnqueueService(
    RefTestManagementContext context,
    IRefTestInvitationTokenProtection tokenProtection,
    ILogger<JobEnqueueService> logger,
    TimeProvider? timeProvider = null, Application.Configurations.EmailConfiguration? email = null,
    ISettingsReader? settingsReader = null)
    : IJobEnqueueService
{
    public int ResultDelayMinutes => email?.ScheduledDelayMinutes ?? 0;

    public async Task<int> GetResultDelayMinutesAsync(CancellationToken ct)
    {
        try
        {
            return settingsReader == null ? ResultDelayMinutes : (await settingsReader.ReadAsync(ct)).Values.DelayMinutes;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            throw new Application.Settings.SettingsValidationException("SETTINGS_UNAVAILABLE");
        }
    }

    private DateTime Now() => (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    private static readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = false
    };

    private IJobPersistenceContext ResolveContext(IJobPersistenceContext? unitOfWorkContext) =>
        unitOfWorkContext ?? context;

    public async Task EnqueueInvitationEmailAsync(RefTest refTest, DateTime? executeAfter = null,
        bool saveChanges = true,
        IJobPersistenceContext? unitOfWorkContext = null,
        InvitationIntent intent = InvitationIntent.Automatic,
        CancellationToken cancellationToken = default)
    {
        var dbContext = ResolveContext(unitOfWorkContext);
        var now = Now();
        // Legacy producers pass the opening. A stored window has its own independent dispatch time.
        var planned = RefTestWindow.PlannedInvitationAt(refTest);
        // A pending manual request retains its delay when a toggle removes the dispatch.
        // An explicit invitation time always wins over a legacy caller's opening argument.
        if (intent == InvitationIntent.Manual && !planned.HasValue && executeAfter > now)
            planned = executeAfter;
        if (refTest.ScheduleRevision.HasValue)
            executeAfter = planned > now ? planned : now;
        else if (planned > (executeAfter ?? now))
            executeAfter = planned;
        var job = StageInvitation(dbContext, refTest, tokenProtection, intent, executeAfter, now);
        if (saveChanges)
            await dbContext.SaveChangesWithRetryAsync(cancellationToken);

        ServiceLoggerMessages.LogEnqueuedInvitationEmail(logger, job.Id, refTest.Id);
    }

    /// <summary>Stage a single binding after the caller has resolved the applicable timing policy.</summary>
    internal static Job StageInvitation(IJobPersistenceContext db, RefTest attempt,
        IRefTestInvitationTokenProtection protection, InvitationIntent intent, DateTime? due, DateTime now)
    {
        // A replacement for an unsent job can reuse the protected token after reloading the attempt.
        var protectedToken = attempt.ProtectedInvitationToken ?? protection.Protect(attempt.GetIssuedToken());
        var payload = new InvitationEmailPayload(attempt.Id, attempt.Token, attempt.ScheduleRevision, intent);
        var job = Job.Create(JobType.InvitationEmail, JsonSerializer.Serialize(payload, _jsonOptions),
            due, now: now, refTestId: attempt.Id);
        // Prepare the job completely before mutating the RefTest, so a payload/protection failure
        // cannot leave a token update staged without the corresponding outbox row.
        attempt.StoreProtectedInvitationToken(protectedToken);
        db.Jobs.Add(job);
        return job;
    }

    public async Task EnqueueResultEmailAsync(ResultEmailPayload payload, DateTime? executeAfter = null,
        bool saveChanges = true,
        IJobPersistenceContext? unitOfWorkContext = null,
        CancellationToken cancellationToken = default)
    {
        var dbContext = ResolveContext(unitOfWorkContext);
        // Even zero-valued grades have no place in either wire contract. A plan has no dispatch intent.
        var payloadJson = payload.Version switch
        {
            3 => JsonSerializer.Serialize(new
            {
                payload.RefTestId, payload.Version, payload.CompletionId, payload.Content
            }, _jsonOptions),
            2 => JsonSerializer.Serialize(new
            {
                payload.RefTestId, payload.Version, payload.CompletionId, payload.IntentId, payload.Content
            }, _jsonOptions),
            _ => JsonSerializer.Serialize(payload, _jsonOptions)
        };
        var job = Job.Create(JobType.ResultEmail, payloadJson, executeAfter, now: Now(), refTestId: payload.RefTestId);

        dbContext.Jobs.Add(job);
        if (saveChanges)
            await dbContext.SaveChangesWithRetryAsync(cancellationToken);

        ServiceLoggerMessages.LogEnqueuedResultEmail(logger, job.Id, payload.RefTestId);
    }

    public async Task EnqueueReportEmailAsync(ReportEmailPayload payload, DateTime? executeAfter = null,
        bool saveChanges = true,
        IJobPersistenceContext? unitOfWorkContext = null,
        CancellationToken cancellationToken = default)
    {
        var dbContext = ResolveContext(unitOfWorkContext);
        var payloadJson = JsonSerializer.Serialize(payload, _jsonOptions);
        var job = Job.Create(JobType.ReportEmail, payloadJson, executeAfter, now: Now());

        dbContext.Jobs.Add(job);
        if (saveChanges)
            await dbContext.SaveChangesWithRetryAsync(cancellationToken);

        ServiceLoggerMessages.LogEnqueuedReportEmail(logger, job.Id, payload.RecipientEmails.Length);
    }

    public async Task EnqueueRefTestExpirationAsync(RefTestExpirationPayload payload, DateTime? executeAfter = null,
        bool saveChanges = true,
        IJobPersistenceContext? unitOfWorkContext = null,
        CancellationToken cancellationToken = default)
    {
        var dbContext = ResolveContext(unitOfWorkContext);
        var payloadJson = JsonSerializer.Serialize(payload, _jsonOptions);
        var job = Job.Create(JobType.RefTestExpiration, payloadJson, executeAfter, now: Now(), refTestId: payload.RefTestId);

        dbContext.Jobs.Add(job);
        if (saveChanges)
            await dbContext.SaveChangesWithRetryAsync(cancellationToken);

        ServiceLoggerMessages.LogJobEnqueued(logger, JobType.RefTestExpiration, job.Id);
    }

    public async Task EnqueueApprovalNotificationAsync(
        ApprovalNotificationEmailPayload payload,
        bool saveChanges = true,
        IJobPersistenceContext? unitOfWorkContext = null,
        CancellationToken cancellationToken = default)
    {
        var dbContext = ResolveContext(unitOfWorkContext);
        var payloadJson = JsonSerializer.Serialize(payload, _jsonOptions);
        var job = Job.Create(JobType.ApprovalNotificationEmail, payloadJson, now: Now());

        dbContext.Jobs.Add(job);
        if (saveChanges)
            await dbContext.SaveChangesWithRetryAsync(cancellationToken);

        ServiceLoggerMessages.LogJobEnqueued(logger, JobType.ApprovalNotificationEmail, job.Id);
    }

    public async Task EnqueueApprovalDecisionEmailAsync(
        ApprovalDecisionEmailPayload payload,
        bool saveChanges = true,
        IJobPersistenceContext? unitOfWorkContext = null,
        CancellationToken cancellationToken = default)
    {
        var dbContext = ResolveContext(unitOfWorkContext);
        var payloadJson = JsonSerializer.Serialize(payload, _jsonOptions);
        var job = Job.Create(JobType.ApprovalDecisionEmail, payloadJson, now: Now());

        dbContext.Jobs.Add(job);
        if (saveChanges)
            await dbContext.SaveChangesWithRetryAsync(cancellationToken);

        ServiceLoggerMessages.LogJobEnqueued(logger, JobType.ApprovalDecisionEmail, job.Id);
    }

    public async Task EnqueuePersonalDataExportChallengeEmailAsync(
        PersonalDataExportChallengeEmailPayload payload,
        bool saveChanges = true,
        IJobPersistenceContext? unitOfWorkContext = null,
        CancellationToken cancellationToken = default)
    {
        var dbContext = ResolveContext(unitOfWorkContext);
        var payloadJson = JsonSerializer.Serialize(payload, _jsonOptions);
        var job = Job.Create(JobType.PersonalDataExportChallengeEmail, payloadJson, now: Now());

        dbContext.Jobs.Add(job);
        if (saveChanges)
            await dbContext.SaveChangesWithRetryAsync(cancellationToken);

        ServiceLoggerMessages.LogJobEnqueued(logger, JobType.PersonalDataExportChallengeEmail, job.Id);
    }

    public async Task EnqueuePersonalDataExportDeliveryEmailAsync(
        PersonalDataExportDeliveryEmailPayload payload,
        bool saveChanges = true,
        IJobPersistenceContext? unitOfWorkContext = null,
        CancellationToken cancellationToken = default)
    {
        var dbContext = ResolveContext(unitOfWorkContext);
        var payloadJson = JsonSerializer.Serialize(payload, _jsonOptions);
        var job = Job.Create(JobType.PersonalDataExportDeliveryEmail, payloadJson, now: Now());

        dbContext.Jobs.Add(job);
        if (saveChanges)
            await dbContext.SaveChangesWithRetryAsync(cancellationToken);

        ServiceLoggerMessages.LogJobEnqueued(logger, JobType.PersonalDataExportDeliveryEmail, job.Id);
    }

    public async Task EnqueuePrivacyWithdrawalChallengeEmailAsync(
        PrivacyWithdrawalChallengeEmailPayload payload,
        bool saveChanges = true,
        IJobPersistenceContext? unitOfWorkContext = null,
        CancellationToken cancellationToken = default)
    {
        var dbContext = ResolveContext(unitOfWorkContext);
        var payloadJson = JsonSerializer.Serialize(payload, _jsonOptions);
        var job = Job.Create(JobType.PrivacyWithdrawalChallengeEmail, payloadJson, now: Now());

        dbContext.Jobs.Add(job);
        if (saveChanges)
            await dbContext.SaveChangesWithRetryAsync(cancellationToken);

        ServiceLoggerMessages.LogJobEnqueued(logger, JobType.PrivacyWithdrawalChallengeEmail, job.Id);
    }

    public async Task<Guid> EnqueuePrivacyWithdrawalBatchAsync(
        PrivacyWithdrawalBatchPayload payload,
        bool saveChanges = true,
        IJobPersistenceContext? unitOfWorkContext = null,
        CancellationToken cancellationToken = default)
    {
        var dbContext = ResolveContext(unitOfWorkContext);
        var payloadJson = JsonSerializer.Serialize(payload, _jsonOptions);
        var job = Job.Create(
            JobType.PrivacyWithdrawalBatch,
            payloadJson,
            privacyWithdrawalBatchId: payload.BatchId,
            now: Now());

        dbContext.Jobs.Add(job);
        if (saveChanges)
            await dbContext.SaveChangesWithRetryAsync(cancellationToken);

        ServiceLoggerMessages.LogJobEnqueued(logger, JobType.PrivacyWithdrawalBatch, job.Id);
        return job.Id;
    }

    public async Task CancelPendingJobsForRefTestAsync(Guid refTestId,
        bool saveChanges = true, IJobPersistenceContext? unitOfWorkContext = null,
        CancellationToken cancellationToken = default)
    {
        var dbContext = ResolveContext(unitOfWorkContext);
        // Per-RefTest jobs (InvitationEmail, ResultEmail, RefTestExpiration — not the batch
        // ReportEmail) carry their RefTest in an indexed column. Jobs queued before that column
        // existed have it null and are matched on their payload instead.
        // ponytail: legacy-payload fallback; drop once no pending job with a null RefTestId remains.
        var pendingJobs = await dbContext.Jobs
            .Where(j => (j.JobType == JobType.InvitationEmail
                         || j.JobType == JobType.ResultEmail
                         || j.JobType == JobType.RefTestExpiration)
                        && (j.Status == JobStatus.Pending || j.Status == JobStatus.Processing)
                        && (j.RefTestId == refTestId || j.RefTestId == null))
            .ToListAsync(cancellationToken);

        var canceledCount = 0;
        foreach (var job in pendingJobs)
        {
            if (job.RefTestId is null && !LegacyPayloadReferences(job, refTestId))
                continue;

            job.Cancel($"RefTest {refTestId} was reset/revived", Now());
            canceledCount++;
        }

        if (canceledCount > 0)
        {
            if (saveChanges)
                await dbContext.SaveChangesWithRetryAsync(cancellationToken);
            ServiceLoggerMessages.LogCanceledCountPendingJobsForRefTestRefTestId(logger, canceledCount, refTestId);
        }
    }

    public async Task CancelPendingResultEmailsAsync(Guid refTestId,
        bool saveChanges = true, IJobPersistenceContext? unitOfWorkContext = null,
        CancellationToken cancellationToken = default)
    {
        var dbContext = ResolveContext(unitOfWorkContext);
        var pendingResultJobs = await dbContext.Jobs
            .Where(j => j.JobType == JobType.ResultEmail
                        && (j.Status == JobStatus.Pending || j.Status == JobStatus.Processing)
                        && (j.RefTestId == refTestId || j.RefTestId == null))
            .ToListAsync(cancellationToken);

        var canceledCount = 0;
        foreach (var job in pendingResultJobs.Where(job => job.RefTestId is not null || LegacyPayloadReferences(job, refTestId)))
        {
            job.Cancel($"RefTest {refTestId} was soft reset (results cleared)", Now());
            canceledCount++;
        }

        if (canceledCount > 0)
        {
            if (saveChanges)
                await dbContext.SaveChangesWithRetryAsync(cancellationToken);
            ServiceLoggerMessages.LogCanceledCountPendingResultEmailJobsForRefTestRefTestId(logger, canceledCount, refTestId);
        }
    }

    /// <summary>Matches a job queued before <see cref="Job.RefTestId"/> existed on its payload.</summary>
    private bool LegacyPayloadReferences(Job job, Guid refTestId)
    {
        // A job cancelled earlier keeps its row but not its payload. There is nothing to match on,
        // and deserializing an empty string throws — which would break this mutation for every
        // other RefTest in the table, not just this one.
        if (string.IsNullOrEmpty(job.Payload))
            return false;

        return job.JobType switch
        {
            JobType.InvitationEmail =>
                JsonSerializer.Deserialize<InvitationEmailPayload>(job.Payload, _jsonOptions)?.RefTestId == refTestId,
            JobType.ResultEmail =>
                JsonSerializer.Deserialize<ResultEmailPayload>(job.Payload, _jsonOptions)?.RefTestId == refTestId,
            JobType.RefTestExpiration =>
                JsonSerializer.Deserialize<RefTestExpirationPayload>(job.Payload, _jsonOptions)?.RefTestId == refTestId,
            _ => false
        };
    }
}
