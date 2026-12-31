using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;

namespace Handball.Belgium.RefTestManagement.Hosting.BackgroundServices;

/// <summary>Advertise the pinned process values only while this host is actually running.</summary>
internal sealed class SettingsObservationService(
    SettingsStartup startup, SettingsHostStore store, IHostApplicationLifetime lifetime,
    TimeProvider clock, ILogger<SettingsObservationService> logger) : BackgroundService
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // A process which failed to start its worker must never acknowledge a new batch size.
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = lifetime.ApplicationStarted.Register(() => ready.TrySetResult());
        await ready.Task.WaitAsync(stoppingToken);
        var snapshot = startup.Snapshot;
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), clock);
        try
        {
            do
            {
                using var timeout = new CancellationTokenSource(Timeout, clock);
                using var linked = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, stoppingToken);
                try
                {
                    await store.HeartbeatAsync(store.ProcessId, startup.Role, snapshot, linked.Token).WaitAsync(linked.Token);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
                {
                    break;
                }
                catch (Exception)
                {
                    // A missed lease restricts settings edits. Existing exams can continue.
                    SettingsObservationLog.RenewalFailed(logger);
                }
            } while (await timer.WaitForNextTickAsync(stoppingToken));
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
            // Normal shutdown while waiting for the next renewal.
        }
        finally
        {
            using var timeout = new CancellationTokenSource(Timeout, clock);
            try
            {
                await store.RemoveAsync(store.ProcessId, timeout.Token).WaitAsync(timeout.Token);
            }
            catch (Exception)
            {
                SettingsObservationLog.RemovalFailed(logger);
            }
        }
    }
}

internal static partial class SettingsObservationLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Settings host observation failed. Retrying on the next interval.")]
    internal static partial void RenewalFailed(ILogger logger);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Settings host observation could not be removed. Its lease will expire.")]
    internal static partial void RemovalFailed(ILogger logger);
}
