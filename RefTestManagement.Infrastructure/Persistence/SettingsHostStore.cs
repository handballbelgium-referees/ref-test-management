using Handball.Belgium.RefTestManagement.Application.Settings;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Persistence;

public sealed class SettingsHostStore(IDbContextFactory<RefTestManagementContext> factory,
    SettingsBaseline baseline, TimeProvider clock, Guid? processId = null)
{
    public Guid ProcessId { get; } = processId ?? Guid.NewGuid();
    private static readonly TimeSpan Lease = TimeSpan.FromSeconds(90);
    private static readonly TimeSpan ObservationInterval = TimeSpan.FromSeconds(30);
    private readonly string _marker = SettingsHostStatus.Marker(baseline);

    public Task HeartbeatAsync(Guid id, string role, SettingsSnapshot startup, CancellationToken ct) =>
        UpdateAsync(db => RenewAsync(db, id, role, startup, ct), ct);

    private async Task RenewAsync(RefTestManagementContext db, Guid id, string role,
        SettingsSnapshot startup, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var cutoff = now - Lease;
        await db.SettingsHostObservations.Where(x => x.LastSeenUtc <= cutoff).ExecuteDeleteAsync(ct);
        var observation = await db.SettingsHostObservations.FindAsync([id], ct);
        if (observation is null)
        {
            observation = new SettingsHostObservation
            {
                Id = id, Role = role, CatalogVersion = SettingsHostStatus.CatalogVersion,
                BaselineMarker = SettingsHostStatus.Marker(startup.Baseline),
                BatchSize = startup.Values.BatchSize,
                PollingIntervalSeconds = startup.Values.PollingIntervalSeconds,
                ObservedRevision = startup.Revision
            };
            db.Add(observation);
        }
        observation.LastSeenUtc = now;
        await db.SaveChangesAsync(ct);
    }

    public Task RemoveAsync(Guid id, CancellationToken ct) =>
        UpdateAsync(db => db.SettingsHostObservations.Where(x => x.Id == id).ExecuteDeleteAsync(ct), ct);

    private async Task UpdateAsync(Func<RefTestManagementContext, Task> update, CancellationToken ct)
    {
        // SQL Server and PostgreSQL use retrying strategies. Reopen the unit of work on each
        // attempt so a failed lease update cannot leave stale tracked state on the next try.
        await using var owner = await factory.CreateDbContextAsync(ct);
        await owner.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            await using var db = await factory.CreateDbContextAsync(token);
            await using var tx = await db.Database.BeginTransactionAsync(token);
            await update(db);
            await ObserveCoverageAsync(db, clock.GetUtcNow().UtcDateTime, token);
            await tx.CommitAsync(token);
        }, ct);
    }

    private bool Matches(IEnumerable<SettingsHostObservation> hosts) => hosts.Select(x => x.Role)
        .Order(StringComparer.Ordinal).SequenceEqual(baseline.ExpectedHosts.Order(StringComparer.Ordinal));

    private bool HasDrift(IEnumerable<SettingsHostObservation> hosts)
    {
        // Read after the query. A concurrent heartbeat can commit while the query is in flight.
        var latest = clock.GetUtcNow().UtcDateTime.AddSeconds(2);
        return hosts.Any(x => x.BaselineMarker != _marker ||
            x.CatalogVersion != SettingsHostStatus.CatalogVersion || x.LastSeenUtc > latest);
    }

    private async Task ObserveCoverageAsync(RefTestManagementContext db, DateTime now, CancellationToken ct)
    {
        var cutoff = now - Lease;
        var active = db.SettingsHostObservations.Where(x => x.LastSeenUtc > cutoff);
        var hosts = await active.AsNoTracking().ToListAsync(ct);
        // Stability belongs to the whole inventory. A departed surplus or conflicting process
        // must not let old leases instantly qualify as a second matching observation.
        if (!Matches(hosts) || HasDrift(hosts))
        {
            await active.Where(x => x.MatchedSinceUtc != null)
                .ExecuteUpdateAsync(set => set.SetProperty(x => x.MatchedSinceUtc, (DateTime?)null), ct);
        }
        else if (hosts.Any(x => x.MatchedSinceUtc == null))
        {
            await active.ExecuteUpdateAsync(set => set.SetProperty(x => x.MatchedSinceUtc, (DateTime?)now), ct);
        }
    }

    public async Task<SettingsHostStatus> StatusAsync(SettingsSnapshot desired, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var cutoff = now - Lease;
        var hosts = await db.SettingsHostObservations.AsNoTracking().Where(x => x.LastSeenUtc > cutoff)
            .ToListAsync(ct);
        var drift = HasDrift(hosts);
        var coverage = Matches(hosts);
        var workers = hosts.Where(x => x.Role is "All" or "Worker").ToArray();
        // A missing process can never be inferred to have restarted from the surviving leases.
        var verified = !drift && coverage && workers.Length > 0 && hosts.Any(x => x.Id == ProcessId) &&
            hosts.All(x => x.MatchedSinceUtc is { } first && x.LastSeenUtc - first >= ObservationInterval);
        var applied = workers.Count(x => x.BatchSize == desired.Values.BatchSize &&
            x.PollingIntervalSeconds == desired.Values.PollingIntervalSeconds);
        int? Active(Func<SettingsHostObservation, int> select) =>
            verified && workers.Select(select).Distinct().Count() == 1 ? select(workers[0]) : null;

        return new SettingsHostStatus(verified, drift, baseline.ExpectedHosts.Length, hosts.Count,
            workers.Length, applied, Active(x => x.BatchSize), Active(x => x.PollingIntervalSeconds),
            applied < workers.Length);
    }
}
