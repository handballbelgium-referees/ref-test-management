using Handball.Belgium.RefTestManagement.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Hosting.BackgroundServices;

public sealed class OperationReceiptCleanupService(
    IDbContextFactory<RefTestManagementContext> factory,
    TimeProvider clock,
    ILogger<OperationReceiptCleanupService> logger) : PollingBackgroundService
{
    protected override TimeSpan Interval => TimeSpan.FromHours(1);

    protected override async Task RunOnceAsync(CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        await RemoveExpiredAsync(db, clock, cancellationToken);
    }

    internal static async Task RemoveExpiredAsync(RefTestManagementContext db, TimeProvider clock,
        CancellationToken cancellationToken)
    {
        // Keep a buffer for in-flight requests and clock differences between hosts.
        var cutoff = clock.GetUtcNow().UtcDateTime.AddHours(-1);
        await db.OperationReceipts.Where(x => x.ExpiresAt < cutoff).ExecuteDeleteAsync(cancellationToken);
    }

    protected override void LogFailure(Exception exception) => logger.LogError("Operation receipt cleanup failed.");
}
