using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Hosting;

/// <summary>One process-wide snapshot for worker throughput and host observations only.</summary>
public sealed class SettingsStartup(IServiceScopeFactory scopeFactory, HostingMode mode)
{
    private SettingsSnapshot? _snapshot;

    internal string Role => mode.ToString();

    internal SettingsSnapshot Snapshot => _snapshot ??
        throw new InvalidOperationException("Application settings have not been initialized.");

    /// <summary>Read once after the database is ready, before any hosted services start.</summary>
    public async Task InitializeAsync(CancellationToken cancellationToken)
    {
        if (_snapshot is not null)
            return;

        await using var scope = scopeFactory.CreateAsyncScope();
        var reader = scope.ServiceProvider.GetRequiredService<ISettingsReader>();
        var snapshot = await reader.ReadAsync(cancellationToken);
        // A deployment lock or inherited pause has no settings revision. The rollout drains
        // producers first. Restrict the update to active reports so concurrent boots are idempotent.
        const SettingId dispatch = SettingId.FeatureDispatchReports;
        if (!snapshot.Values.Features[dispatch] && snapshot.Source(dispatch) != SettingSource.Saved)
        {
            var factory = scope.ServiceProvider.GetRequiredService<IDbContextFactory<RefTestManagementContext>>();
            await using var db = await factory.CreateDbContextAsync(cancellationToken);
            var now = DateTime.UtcNow;
            await db.Jobs.Where(job => job.JobType == JobType.ReportEmail &&
                    (job.Status == JobStatus.Pending || job.Status == JobStatus.Processing))
                .ExecuteUpdateAsync(set => set
                    .SetProperty(job => job.Status, JobStatus.Cancelled)
                    .SetProperty(job => job.Disposition, JobDisposition.ReissueRequired)
                    .SetProperty(job => job.Payload, string.Empty)
                    .SetProperty(job => job.ProtectedRecipientKey, (string?)null)
                    .SetProperty(job => job.ErrorMessage, JobDiagnosticCode.ReportReissueRequired)
                    .SetProperty(job => job.LockedUntil, (DateTime?)null)
                    .SetProperty(job => job.HeldUntil, (DateTime?)null)
                    .SetProperty(job => job.CompletedAt, now)
                    .SetProperty(job => job.Version, job => job.Version + 1), cancellationToken);
        }
        cancellationToken.ThrowIfCancellationRequested();
        Interlocked.CompareExchange(ref _snapshot, snapshot, null);
    }
}
