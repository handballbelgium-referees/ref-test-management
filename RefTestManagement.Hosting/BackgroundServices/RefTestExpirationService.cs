using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Handball.Belgium.RefTestManagement.Infrastructure.Queries;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Hosting.BackgroundServices;

/// <summary>
/// Background service that checks for expired RefTests and enqueues specific jobs to handle them.
/// This approach is more efficient than processing all tests - it only creates jobs for tests that need action.
/// </summary>
public class RefTestExpirationService : PollingBackgroundService
{
    private readonly IServiceProvider _serviceProvider;
    private readonly ILogger<RefTestExpirationService> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _checkInterval;
    private readonly TimeSpan _startupDelay;
    private readonly TimeSpan _expirationIfNotStarted;

    public RefTestExpirationService(
        IServiceProvider serviceProvider,
        ILogger<RefTestExpirationService> logger,
        RefTestExpirationConfiguration? configuration = null,
        TimeProvider? timeProvider = null)
    {
        _serviceProvider = serviceProvider;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;

        configuration ??= new RefTestExpirationConfiguration();
        _checkInterval = TimeSpan.FromMinutes(configuration.ExpirationCheckIntervalMinutes);
        _startupDelay = TimeSpan.FromSeconds(configuration.StartupDelaySeconds);
        _expirationIfNotStarted = configuration.ExpirationIfNotStarted;
    }

    protected override TimeSpan StartupDelay => _startupDelay;

    protected override TimeSpan Interval => _checkInterval;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        ServiceLoggerMessages.LogServiceStarting(_logger, nameof(RefTestExpirationService));
        await base.ExecuteAsync(stoppingToken);
        ServiceLoggerMessages.LogServiceStopping(_logger, nameof(RefTestExpirationService));
    }

    protected override Task RunOnceAsync(CancellationToken cancellationToken) =>
        CheckAndEnqueueExpiredTestsAsync(cancellationToken);

    protected override void LogFailure(Exception exception) =>
        ServiceLoggerMessages.LogServiceError(_logger, exception, nameof(RefTestExpirationService));

    private async Task CheckAndEnqueueExpiredTestsAsync(CancellationToken cancellationToken)
    {
        using var scope = _serviceProvider.CreateScope();
        var contextFactory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<RefTestManagementContext>>();
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        var jobEnqueueService = scope.ServiceProvider.GetRequiredService<IJobEnqueueService>();

        var expiredTests = await LoadDueTestsAsync(
            context, _timeProvider.GetUtcNow().UtcDateTime, _expirationIfNotStarted, MaxTestsPerSweep, cancellationToken);

        if (expiredTests.Count == 0)
        {
            ServiceLoggerMessages.LogNoPotentiallyExpiredTests(_logger);
            return;
        }

        ServiceLoggerMessages.LogCheckingExpiredTests(_logger, expiredTests.Count);

        foreach (var test in expiredTests)
        {
            // An in-progress test has answers worth scoring; one that was never started does not.
            var action = test.Status == RefTestStatus.InProgress
                ? RefTestExpirationAction.AutoComplete
                : RefTestExpirationAction.MarkAsExpired;

            await jobEnqueueService.EnqueueRefTestExpirationAsync(
                new RefTestExpirationPayload(test.Id, action),
                executeAfter: null,
                cancellationToken: cancellationToken);

            ServiceLoggerMessages.LogEnqueuedExpirationJob(_logger, action, test.Id);
        }

        ServiceLoggerMessages.LogEnqueuedExpirationJobs(_logger, expiredTests.Count);
    }

    /// <summary>
    /// Upper bound on tests handled per sweep. A backlog (for example after downtime) drains over
    /// subsequent sweeps, oldest first, instead of loading every due row into memory at once.
    /// </summary>
    internal const int MaxTestsPerSweep = 500;

    /// <summary>
    /// Loads at most <paramref name="limit"/> due tests, oldest first. The predicate runs in the
    /// database; only the ID and status are projected because the action depends on the status.
    /// </summary>
    internal static async Task<List<(Guid Id, RefTestStatus Status)>> LoadDueTestsAsync(
        RefTestManagementContext context,
        DateTime now,
        TimeSpan expirationIfNotStarted,
        int limit,
        CancellationToken cancellationToken)
    {
        var rows = await context.RefTests
            .Where(RefTestExpirationQueries.IsDueForExpiration(now, expirationIfNotStarted))
            // Skip tests whose expiration job is still queued or running, so stuck rows cannot hold
            // the batch and are not enqueued twice.
            .Where(rt => !context.Jobs.Any(job =>
                job.RefTestId == rt.Id
                && job.JobType == JobType.RefTestExpiration
                && (job.Status == JobStatus.Pending || job.Status == JobStatus.Processing)))
            .OrderBy(rt => rt.CreatedAt)
            .ThenBy(rt => rt.Id)
            .Take(limit)
            .Select(rt => new { rt.Id, rt.Status })
            .ToListAsync(cancellationToken);
        return rows.ConvertAll(rt => (rt.Id, rt.Status));
    }
}
