using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.ExamSessions;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Queries;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Hosting.BackgroundServices;

/// <summary>Close due sittings in bounded batches. Never log an exception containing a roster or delivery data.</summary>
public sealed class SessionPublicationService(IServiceScopeFactory scopes, TimeProvider clock,
    ILogger<SessionPublicationService> logger) : PollingBackgroundService
{
    protected override TimeSpan Interval => TimeSpan.FromSeconds(15);

    protected override void LogFailure(Exception exception) => PublicationLog.ScanFailed(logger);

    protected override async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopes.CreateAsyncScope();
        var services = scope.ServiceProvider;
        var factory = services.GetRequiredService<IDbContextFactory<RefTestManagementContext>>();
        await using var scan = await factory.CreateDbContextAsync(cancellationToken);
        var due = await scan.DuePublicationsAsync(clock.GetUtcNow().UtcDateTime, cancellationToken);
        foreach (var item in due)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                await using var sitting = scopes.CreateAsyncScope();
                var current = sitting.ServiceProvider;
                var handler = new CloseExamSessionHandler(current.GetRequiredService<IPublicationUnitOfWork>,
                    current.GetRequiredService<EmailConfiguration>(), clock, current.GetRequiredService<RefTestExpirationConfiguration>(),
                    current.GetRequiredService<ISettingsReader>());
                await handler.HandleAsync(item.Id, item.Cycle, cancellationToken);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                LogFailure(ex);
                await using var backoff = await factory.CreateDbContextAsync(cancellationToken);
                try
                {
                    await backoff.BackOffPublicationAsync(item, clock.GetUtcNow().UtcDateTime, cancellationToken);
                }
                catch (DbUpdateException)
                {
                    // A concurrent edit can supersede the delayed retry. The next sweep re-reads the guard.
                    PublicationLog.ScanFailed(logger);
                }
            }
        }
    }
}

internal static partial class PublicationLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Session publication check failed. A later sweep will retry.")]
    public static partial void ScanFailed(ILogger logger);
}
