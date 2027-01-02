using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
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

    private static readonly IReadOnlyDictionary<string, DiagnosticCode> FailureCodes =
        Enum.GetValues<DiagnosticCode>().Where(code => JobDiagnosticCode.IsKnown(OperationalDiagnostic.NameOf(code)))
            .ToDictionary(OperationalDiagnostic.NameOf, StringComparer.Ordinal);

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

    protected override void LogFailure(Exception exception) =>
        OperationalDiagnostic.Write(_logger, OperationalDiagnostic.Classify(exception, DiagnosticCode.JobFailed),
            DiagnosticOperation.Queue);

    internal async Task ProcessJobsAsync(CancellationToken cancellationToken)
    {
        using var diagnostics = DiagnosticReference.Begin();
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
            using var diagnostics = DiagnosticReference.Begin();

            if (failedJob.JobType == JobType.ResultEmail)
            {
                var uncertain = factory != null && await ResultEmailJobHandler.ReconcileFailedJobAsync(
                    factory, failedJob.JobId, now, logger, cancellationToken);
                OperationalDiagnostic.Write(logger, uncertain ? DiagnosticCode.DispatchUncertain : DiagnosticCode.LeaseExhausted,
                    DiagnosticOperation.Job, uncertain ? DiagnosticOutcome.ReviewRequired : DiagnosticOutcome.Terminal,
                    kind: failedJob.JobType, attempt: failedJob.Attempts, limit: maxAttempts);
            }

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
                OperationalDiagnostic.Write(logger, DiagnosticCode.CleanupFailed, DiagnosticOperation.Export,
                    kind: failedJob.JobType, attempt: failedJob.Attempts);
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
        using var diagnostics = DiagnosticReference.Begin();
        var clock = serviceProvider.GetService<TimeProvider>();
        int? status = null;
        var failedAttempt = false;

        try
        {
            // The job is already locked — <see cref="IJobQueueStore.ClaimJobAsync"/> took ownership in one statement
            // before this method was reached.
            ServiceLoggerMessages.LogProcessingJob(logger, job.JobType, job.Attempts + 1, maxAttempts);

            // Missing registration remains a retryable failure, distinct from an invalid payload.
            var handler = serviceProvider.GetKeyedService<IJobHandler>(job.JobType)
                          ?? throw new HandlerUnavailableException();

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
            if (job.Status == JobStatus.Processing)
                job.MarkAsCompleted(clock?.GetUtcNow().UtcDateTime);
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
        }
        catch (Exception ex)
        {
            var reason = Reason(ex);
            var code = OperationalDiagnostic.NameOf(reason);
            var now = clock?.GetUtcNow().UtcDateTime;
            status = (ex as EmailException)?.StatusCode;
            if (ex is LegacyReportPayloadException or UnboundResultPayloadException)
                job.Cancel(code, now);
            else if (ex is JobPayloadException)
                job.MarkAsPermanentlyFailed(code, now);
            else
                job.MarkAsFailed(code, maxAttempts, now);
            failedAttempt = true;
        }

        // A failure of this save is not a second handler failure. In particular, never
        // retry a handoff, increment the attempt again or claim success until it commits.
        try
        {
            await jobQueueStore.SaveChangesAsync(cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            OperationalDiagnostic.Write(logger, DiagnosticCode.WriteUnconfirmed, DiagnosticOperation.Database,
                DiagnosticOutcome.Unconfirmed, kind: job.JobType);
            throw;
        }

        if (jobQueueStore is EfJobQueueStore { LastSaveSuperseded: true })
        {
            OperationalDiagnostic.Write(logger, DiagnosticCode.JobSuperseded, DiagnosticOperation.Job,
                DiagnosticOutcome.Superseded, LogLevel.Information, job.JobType);
            return;
        }

        if (failedAttempt && job.JobType == JobType.ResultEmail && job.Status == JobStatus.Failed &&
            serviceProvider.GetService<IDbContextFactory<RefTestManagementContext>>() is { } factory &&
            await ResultEmailJobHandler.ReconcileFailedJobAsync(factory, job.Id,
                (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime, logger, cancellationToken))
        {
            OperationalDiagnostic.Write(logger, DiagnosticCode.DispatchUncertain, DiagnosticOperation.Job,
                DiagnosticOutcome.ReviewRequired, kind: job.JobType, attempt: job.Attempts, limit: maxAttempts);
            return;
        }

        if (job.Status == JobStatus.Completed)
            ServiceLoggerMessages.LogJobCompleted(logger, job.JobType);
        else if (job.Status is JobStatus.Failed or JobStatus.Cancelled ||
                 failedAttempt && job.Status == JobStatus.Pending && job.Disposition != JobDisposition.Held)
            ReportOutcome(logger, job, maxAttempts, status);
    }

    private sealed class HandlerUnavailableException : Exception;

    private static DiagnosticCode Reason(Exception error) => error switch
    {
        HandlerUnavailableException => DiagnosticCode.HandlerUnavailable,
        LegacyReportPayloadException => DiagnosticCode.ReportUnbound,
        UnboundResultPayloadException => DiagnosticCode.ResultUnbound,
        JobPayloadException payload => payload.Reason,
        PersonalDataExportEmailDeliveryException or PrivacyWithdrawalEmailDeliveryException =>
            DiagnosticCode.VerificationFailed,
        PersonalDataExportDeliveryException => DiagnosticCode.ExportFailed,
        PrivacyWithdrawalBatchProcessingException => DiagnosticCode.PrivacyProcessingFailed,
        ScoringUnavailableException => DiagnosticCode.ScoringUnavailable,
        RulesQuestionsUnavailableException => DiagnosticCode.QuestionsUnavailable,
        EmailException { ConfirmedRejection: true, StatusCode: null or (>= 400 and < 500 and not 408) } =>
            DiagnosticCode.MailRejected,
        EmailException => DiagnosticCode.MailFailed,
        _ => OperationalDiagnostic.Classify(error, DiagnosticCode.JobFailed)
    };

    private static void ReportOutcome(ILogger logger, Job job, int maxAttempts, int? status)
    {
        // Read the saved decision, including handler-owned terminal states. A later hold
        // or a superseding claim must never inherit the losing worker's provider facts.
        var code = job.ErrorMessage is { } value && FailureCodes.TryGetValue(value, out var saved)
            ? saved : job.Status == JobStatus.Cancelled ? DiagnosticCode.JobCancelled : DiagnosticCode.JobFailed;
        var outcome = code switch
        {
            DiagnosticCode.DispatchUncertain or DiagnosticCode.PrivacyReviewRequired
                or DiagnosticCode.ReportReissueRequired => DiagnosticOutcome.ReviewRequired,
            DiagnosticCode.ReportUnbound or DiagnosticCode.ResultUnbound => DiagnosticOutcome.Quarantined,
            _ when job.Status == JobStatus.Cancelled => DiagnosticOutcome.Cancelled,
            _ when job.Status == JobStatus.Pending => DiagnosticOutcome.RetryPending,
            _ => DiagnosticOutcome.Terminal
        };
        OperationalDiagnostic.Write(logger, code, DiagnosticOperation.Job, outcome,
            outcome == DiagnosticOutcome.Cancelled ? LogLevel.Information : LogLevel.Warning,
            job.JobType, job.Attempts, maxAttempts, status);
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
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            OperationalDiagnostic.Write(_logger, DiagnosticCode.CleanupFailed, DiagnosticOperation.Cleanup);
        }
    }
}
