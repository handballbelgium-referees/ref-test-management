using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Hosting.BackgroundServices;

/// <summary>
/// Background service that processes jobs from a database queue
/// </summary>
public class BackgroundJobService : PollingBackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<BackgroundJobService> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly SettingsStartup? _startup;
    private readonly TimeSpan _pollingInterval;
    private readonly TimeSpan _lockDuration;
    private readonly TimeSpan _startupDelay;
    private readonly int _maxAttempts;
    private readonly int _batchSize;
    private readonly bool _enableCleanup;
    private readonly TimeSpan _cleanupInterval;
    private readonly TimeSpan _retainCompletedJobs;
    private readonly TimeSpan _retainFailedJobs;
    private DateTime _lastCleanupTime;

    private const string MaskingFailedMessage =
        "Job failed. The original error message was withheld because it could not be scrubbed of personal data.";
    public BackgroundJobService(
        IServiceProvider serviceProvider,
        ILogger<BackgroundJobService> logger,
        BackgroundJobConfiguration? configuration = null)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
        _timeProvider = serviceProvider.GetService<TimeProvider>() ?? TimeProvider.System;
        _startup = serviceProvider.GetService<SettingsStartup>();

        configuration ??= new BackgroundJobConfiguration();
        _pollingInterval = TimeSpan.FromSeconds(configuration.PollingIntervalSeconds);
        _lockDuration = TimeSpan.FromMinutes(configuration.LockDurationMinutes);
        _startupDelay = TimeSpan.FromSeconds(configuration.StartupDelaySeconds);
        _maxAttempts = configuration.MaxAttempts;
        _batchSize = configuration.BatchSize;
        _enableCleanup = configuration.EnableCleanup;
        _cleanupInterval = TimeSpan.FromHours(configuration.CleanupIntervalHours);
        _retainCompletedJobs = TimeSpan.FromDays(configuration.RetainCompletedJobsDays);
        _retainFailedJobs = TimeSpan.FromDays(configuration.RetainFailedJobsDays);
        _lastCleanupTime = DateTime.MinValue;
    }

    protected override TimeSpan StartupDelay => _startupDelay;

    // A hosted service may be constructed before startup readiness. Both values use the same
    // immutable snapshot as the heartbeat, even if a later settings revision is already available.
    internal int ActiveBatchSize => _startup?.Snapshot.Values.BatchSize ?? _batchSize;
    internal TimeSpan ActivePollingInterval => _startup is null ? _pollingInterval :
        TimeSpan.FromSeconds(_startup.Snapshot.Values.PollingIntervalSeconds);

    protected override TimeSpan Interval => ActivePollingInterval;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        ServiceLoggerMessages.LogServiceStarting(_logger, nameof(BackgroundJobService));
        await base.ExecuteAsync(stoppingToken);
        ServiceLoggerMessages.LogServiceStopping(_logger, nameof(BackgroundJobService));
    }

    protected override async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        await ProcessJobsAsync(cancellationToken);

        if (_enableCleanup && ShouldRunCleanup())
        {
            await CleanupOldJobsAsync(cancellationToken);
            _lastCleanupTime = _timeProvider.GetUtcNow().UtcDateTime;
        }
    }

    // Anything raised while processing jobs can have travelled through a payload or an email
    // provider response, so mask before the exception reaches a log sink.
    protected override void LogFailure(Exception exception) =>
        ServiceLoggerMessages.LogServiceError(_logger, LogRedaction.MaskEmails(exception), nameof(BackgroundJobService));

    internal async Task ProcessJobsAsync(CancellationToken cancellationToken)
    {
        using var scope = _serviceProvider.CreateScope();
        var jobQueueStore = scope.ServiceProvider.GetRequiredService<IJobQueueStore>();
        var exportRequestCleanup =
            scope.ServiceProvider.GetRequiredService<IPersonalDataExportRequestCleanup>();

        var features = scope.ServiceProvider.GetService<FeatureAccess>();
        var paused = await FeatureDispatchPolicy.PausedAsync(features, cancellationToken);
        await FailExpiredFinalAttemptJobsAsync(
            jobQueueStore,
            exportRequestCleanup,
            _logger,
            _maxAttempts,
            ActiveBatchSize,
            cancellationToken,
            _timeProvider,
            scope.ServiceProvider.GetService<IDbContextFactory<RefTestManagementContext>>(),
            paused,
            features);

        // Find jobs that are ready to be processed
        // Note: This query mirrors the logic in Job.IsReadyToProcess() for database-level filtering
        //
        // Processing jobs whose lock has expired are reclaimed too. Nothing else recovers them:
        // a worker that dies, or throws on its way into MarkAsFailed, leaves the row Processing
        // forever, and cleanup only ever deletes Completed/Failed/Cancelled rows.
        //
        // Only the ids are read. The row itself is loaded after the claim succeeds, because
        // claiming is what decides whether this worker may touch it at all.
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var ready = await jobQueueStore.GetReadyJobIdsAsync(now, _maxAttempts, ActiveBatchSize, cancellationToken, paused);
        await ProcessCandidatesAsync(ready, maintenance: false, cancellationToken);

        // A paused result can still replace a legacy payload, plan a release or recover an
        // accepted receipt. Give it a bounded pass independent of a backlog of other mail.
        if (paused.Contains(JobType.ResultEmail))
        {
            var results = await jobQueueStore.GetReadyJobIdsAsync(now, _maxAttempts, ActiveBatchSize,
                cancellationToken, [JobType.ResultEmail], maintenance: true);
            await ProcessCandidatesAsync(results, maintenance: true, cancellationToken);
        }

        var heldTypes = paused.Where(Job.UsesMailReceipts).ToArray();
        if (heldTypes.Length > 0)
        {
            var held = await jobQueueStore.GetReadyJobIdsAsync(now, _maxAttempts, ActiveBatchSize,
                cancellationToken, heldTypes, maintenance: true);
            await ProcessCandidatesAsync(held, maintenance: true, cancellationToken);
        }
        if (ready.Count == 0 && paused.Length == 0)
            ServiceLoggerMessages.LogNoJobsAvailable(_logger);
    }

    private async Task ProcessCandidatesAsync(IReadOnlyList<Guid> candidateIds, bool maintenance,
        CancellationToken cancellationToken)
    {
        if (candidateIds.Count == 0)
            return;

        ServiceLoggerMessages.LogJobsFound(_logger, candidateIds.Count);

        foreach (var candidateId in candidateIds.TakeWhile(_ => !cancellationToken.IsCancellationRequested))
        {
            // Keep each tracked claim, its handlers and the final status in one operation scope.
            await using var operation = _serviceProvider.CreateAsyncScope();
            var queue = operation.ServiceProvider.GetRequiredService<IJobQueueStore>();
            var job = await queue.ClaimJobAsync(
                candidateId,
                _maxAttempts,
                _lockDuration,
                cancellationToken,
                maintenance);

            // Lost the race — another instance holds the lock now.
            if (job is null)
                continue;

            await ProcessJobAsync(
                job,
                operation.ServiceProvider,
                queue,
                _logger,
                _maxAttempts,
                cancellationToken);
        }
    }

    internal static async Task<int> FailExpiredFinalAttemptJobsAsync(
        IJobQueueStore jobQueueStore,
        IPersonalDataExportRequestCleanup exportRequestCleanup,
        ILogger logger,
        int maxAttempts,
        int batchSize,
        CancellationToken cancellationToken,
        TimeProvider? clock = null,
        IDbContextFactory<RefTestManagementContext>? factory = null,
        JobType[]? pausedTypes = null,
        FeatureAccess? features = null)
    {
        var now = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;

        async Task<bool> CanExhaustLeaseAsync(JobType type, CancellationToken ct) =>
            FeatureDispatchPolicy.DispatchSetting(type) is not { } id ||
            features is not null && (await features.TryReadAsync(ct))?.Values.Features.Available(id) == true;

        var failedJobs = await jobQueueStore.FailExpiredFinalAttemptJobsAsync(
            now,
            maxAttempts,
            batchSize,
            cancellationToken,
            pausedTypes,
            pausedTypes is null ? null : CanExhaustLeaseAsync);
        foreach (var failedJob in failedJobs)
        {
            ServiceLoggerMessages.LogJobFailedPermanently(
                logger,
                failedJob.JobId,
                failedJob.JobType,
                failedJob.Attempts);

            if (failedJob.JobType == JobType.ResultEmail && factory != null)
                await ResultEmailJobHandler.ReconcileFailedJobAsync(
                    factory, failedJob.JobId, now, logger, cancellationToken);

            if (failedJob.JobType != JobType.PersonalDataExportDeliveryEmail)
                continue;

            try
            {
                await exportRequestCleanup.ClearExpiredChallengesAsync(
                    now,
                    cancellationToken);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // The failed job is already durable. The duplicate-aware cleanup service retries
                // clearing a verified request after active delivery work ends.
                ServiceLoggerMessages.LogTerminalExportCleanupFailed(logger, failedJob.JobId);
            }
        }

        return failedJobs.Count;
    }

    /// <summary>
    /// Runs one claimed job and records the outcome.
    /// </summary>
    /// <remarks>
    /// Static and internal so this failure policy can be tested without standing up the hosted
    /// service and polling loop. The work itself lives behind <see cref="IJobHandler"/>, so a test
    /// supplies a handler that throws whatever it wants to assert about.
    /// </remarks>
    internal static async Task ProcessJobAsync(
        Job job,
        IServiceProvider serviceProvider,
        IJobQueueStore jobQueueStore,
        ILogger logger,
        int maxAttempts,
        CancellationToken cancellationToken)
    {
        var clock = serviceProvider.GetService<TimeProvider>();

        try
        {
            // The job is already locked — <see cref="IJobQueueStore.ClaimJobAsync"/> took ownership in one statement
            // before this method was reached.
            ServiceLoggerMessages.LogProcessingJob(logger, job.Id, job.JobType, job.Attempts + 1, maxAttempts);

            // Resolved by key rather than through GetRequiredKeyedService so an unregistered job
            // type still reports itself by name instead of as a DI resolution failure.
            var handler = serviceProvider.GetKeyedService<IJobHandler>(job.JobType)
                          ?? throw new InvalidOperationException($"Unknown job type: {job.JobType}");

            // Jobs run one at a time on this scope, so the current job id is unambiguous.
            var jobExecution = serviceProvider.GetService<JobExecutionContext>();
            if (jobExecution is not null)
                jobExecution.CurrentJobId = job.Id;
            try
            {
                await handler.HandleAsync(job, cancellationToken);
            }
            finally
            {
                if (jobExecution is not null)
                    jobExecution.CurrentJobId = null;
            }

            // A hold, reschedule or explicit terminal outcome is already the handler's decision.
            if (job.Status != JobStatus.Processing)
            {
                await jobQueueStore.SaveChangesAsync(cancellationToken);
                return;
            }

            job.MarkAsCompleted(clock?.GetUtcNow().UtcDateTime);
            await jobQueueStore.SaveChangesAsync(cancellationToken);

            if (job.Status == JobStatus.Completed)
                ServiceLoggerMessages.LogJobCompleted(logger, job.Id, job.JobType);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // Host shutdown is not a job failure. Leave the row Processing so its lock expires and
            // another worker reclaims it without losing an attempt.
            throw;
        }
        catch (Exception ex) when (job.Status == JobStatus.Pending && job.Disposition == JobDisposition.Held ||
            job.IsDispatchMaintenance && job.Status == JobStatus.Processing && ex is not JobPayloadException)
        {
            // Maintenance may encounter a transient directory or eligibility failure.
            // It was never authorized to send, so do not spend a delivery attempt.
            job.Hold((clock ?? TimeProvider.System).GetUtcNow().UtcDateTime.AddMinutes(1));
            await jobQueueStore.SaveChangesAsync(cancellationToken);
        }
        catch (Exception ex)
        {
            // Mark as failed. The message is persisted to Job.ErrorMessage and that column is not
            // reached by the privacy erasure path, so scrub any address an exception or a
            // third-party API response may have embedded before it is stored or logged.
            //
            // Masking runs a regex with a timeout, so it can throw in its own right. If that were
            // allowed to escape, MarkAsFailed and the save below would never run and the job
            // would be stranded at Processing.
            string errorMessage;
            try
            {
                // Data from a renderer or provider can include much more than an address.
                errorMessage = job.JobType == JobType.ResultEmail && ex is not JobPayloadException
                    ? "Result delivery failed. Check the publication and delivery history."
                    : LogRedaction.MaskEmailsInText(ex.Message) ?? string.Empty;
            }
            catch (Exception maskEx)
            {
                ServiceLoggerMessages.LogErrorMessageMaskingFailed(logger, maskEx, job.Id);
                errorMessage = MaskingFailedMessage;
            }

            if (ex is LegacyReportPayloadException or UnboundResultPayloadException)
            {
                // Unbound payloads cannot be safely associated with a participant and completion.
                // Quarantine them before they can send data, and clear the payload.
                job.Cancel(errorMessage, clock?.GetUtcNow().UtcDateTime);
            }
            else if (ex is JobPayloadException)
            {
                // The payload will not parse on a retry either, so stop here instead of holding a
                // slot in the queue for two more passes.
                job.MarkAsPermanentlyFailed(errorMessage, clock?.GetUtcNow().UtcDateTime);
            }
            else
            {
                job.MarkAsFailed(errorMessage, maxAttempts, clock?.GetUtcNow().UtcDateTime);
            }

            await jobQueueStore.SaveChangesAsync(cancellationToken);

            if (job.Status == JobStatus.Failed)
            {
                ServiceLoggerMessages.LogJobFailedPermanently(logger, job.Id, job.JobType, job.Attempts);
                if (job.JobType == JobType.ResultEmail &&
                    serviceProvider.GetService<IDbContextFactory<RefTestManagementContext>>() is { } factory)
                    await ResultEmailJobHandler.ReconcileFailedJobAsync(factory, job.Id,
                        (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime, logger, cancellationToken);
            }
            else if (job.Status == JobStatus.Pending)
            {
                ServiceLoggerMessages.LogJobFailed(logger, job.Id, job.JobType, job.Attempts, maxAttempts,
                    errorMessage);
            }
        }
    }

    private bool ShouldRunCleanup()
    {
        return _lastCleanupTime == DateTime.MinValue ||
               _timeProvider.GetUtcNow().UtcDateTime - _lastCleanupTime >= _cleanupInterval;
    }

    private async Task CleanupOldJobsAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var scope = _serviceProvider.CreateScope();
            var jobQueueStore = scope.ServiceProvider.GetRequiredService<IJobQueueStore>();

            var now = _timeProvider.GetUtcNow().UtcDateTime;
            var completedCutoff = now - _retainCompletedJobs;
            var failedCutoff = now - _retainFailedJobs;

            ServiceLoggerMessages.LogCleanupStarting(_logger, "Jobs", (int)_retainCompletedJobs.TotalDays);

            var deletedCount = await jobQueueStore.DeleteOldJobsAsync(
                completedCutoff,
                failedCutoff,
                cancellationToken);
            ServiceLoggerMessages.LogCleanupCompleted(_logger, "Jobs", deletedCount);
        }
        catch (Exception ex)
        {
            ServiceLoggerMessages.LogCleanupError(_logger, ex, "Jobs");
        }
    }
}
