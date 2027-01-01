using System.Collections.Immutable;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Hosting;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class SettingsHostStatusTests
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DeploymentPauseRetiresOnlyUnsentReportsBeforeHostsStart(bool locked)
    {
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var report = Job.Create(JobType.ReportEmail, "{}");
        var accepted = Job.Create(JobType.ReportEmail, "{}");
        accepted.MarkAsCompleted();
        var other = Job.Create(JobType.InvitationEmail, "{}");
        db.Jobs.AddRange(report, accepted, other);
        await db.SaveChangesAsync(Cancellation);
        const SettingId dispatch = SettingId.FeatureDispatchReports;
        var baseline = SettingsBaseline.Default with
        {
            Values = SettingsBaseline.Default.Values with { Features = FeatureSelection.Defaults.With(dispatch, false) },
            Locks = locked ? [dispatch] : []
        };
        var factory = new SettingsTestFactory(() => database.CreateContext());
        await using var services = new ServiceCollection()
            .AddSingleton<IDbContextFactory<RefTestManagementContext>>(factory)
            .AddSingleton<ISettingsStore>(new EfSettingsStore(factory, baseline))
            .AddScoped<ISettingsReader, EffectiveSettingsReader>().BuildServiceProvider();
        var scope = services.GetRequiredService<IServiceScopeFactory>();
        await Task.WhenAll(new SettingsStartup(scope, HostingMode.Api).InitializeAsync(Cancellation),
            new SettingsStartup(scope, HostingMode.Worker).InitializeAsync(Cancellation));
        await new SettingsStartup(scope, HostingMode.Worker).InitializeAsync(Cancellation);
        await db.Entry(report).ReloadAsync(Cancellation);
        Assert.Equal(JobDisposition.ReissueRequired, report.Disposition);
        Assert.Equal(JobStatus.Cancelled, report.Status);
        Assert.Empty(report.Payload);
        Assert.Equal(2, report.Version);
        Assert.Equal(2, await db.Jobs.CountAsync(j => j.Disposition == JobDisposition.None, Cancellation));
        Assert.False(await db.ApplicationSettings.AnyAsync(Cancellation));
    }

    [Fact]
    public async Task CombinedHostRequiresTwoReportsThirtySecondsApart()
    {
        using var cluster = new Cluster("All");
        var host = new Host("All", cluster.Startup);
        Assert.False((await cluster.Status()).CanEdit);
        await cluster.Report(host);
        cluster.Clock.Advance(29);
        await cluster.Report(host);
        Assert.False((await cluster.Status()).CanEdit);
        cluster.Clock.Advance(1);
        Assert.False((await cluster.Status()).CanEdit);
        await cluster.Report(host);
        var ready = await cluster.Status();
        Assert.True(ready.CanEdit);
        Assert.False(ready.Drift);
        Assert.Equal(1, ready.Expected);
        Assert.Equal(1, ready.Reporting);
        Assert.Equal(1, ready.Workers);
        Assert.Equal(1, ready.AppliedWorkers);
        Assert.False(ready.PendingRestart);
        Assert.Equal(cluster.Startup.Values.BatchSize, ready.ActiveBatchSize);
        Assert.Equal(cluster.Startup.Values.PollingIntervalSeconds, ready.ActivePollingIntervalSeconds);

        await cluster.Remove(host);
        var stopped = await cluster.Status();
        Assert.False(stopped.CanEdit);
        Assert.Equal(0, stopped.Reporting);
        Assert.Null(stopped.ActiveBatchSize);
    }

    [Fact]
    public async Task ReplacementCannotClaimAFreshLeaseFromItsPredecessor()
    {
        using var cluster = new Cluster("All");
        var previous = new Host("All", cluster.Startup);
        await cluster.TwoRounds(previous);
        Assert.True((await cluster.Status()).CanEdit);

        var replacement = cluster.Store(cluster.Startup.Baseline);
        Assert.NotEqual(previous.Id, replacement.ProcessId);
        var status = await replacement.StatusAsync(cluster.Startup, Cancellation);
        Assert.Equal(status.Expected, status.Reporting);
        Assert.False(status.CanEdit);
        Assert.Null(status.ActiveBatchSize);
        Assert.Null(status.ActivePollingIntervalSeconds);
    }

    [Fact]
    public async Task OnlyWorkerRestartsCountTowardTheDesiredBatchSizeAndPollingInterval()
    {
        using var cluster = new Cluster("Api", "Worker", "Worker");
        var api = new Host("Api", cluster.Startup);
        var first = new Host("Worker", cluster.Startup);
        var second = new Host("Worker", cluster.Startup);
        await cluster.TwoRounds(api, first, second);
        var desired = SettingsResolver.Apply(cluster.Startup,
            [new(SettingId.BatchSize, new(Number: 36)), new(SettingId.PollingIntervalSeconds, new(Number: 8))])
            with { Revision = 1 };
        var pending = await cluster.Status(desired);
        Assert.True(pending.CanEdit);
        Assert.True(pending.PendingRestart);
        Assert.Equal(0, pending.AppliedWorkers);
        Assert.Equal(cluster.Startup.Values.BatchSize, pending.ActiveBatchSize);

        await cluster.Remove(api);
        api = new Host("Api", desired);
        await cluster.TwoRounds(api, first, second);
        var apiOnly = await cluster.Status(desired);
        Assert.True(apiOnly.PendingRestart);
        Assert.Equal(0, apiOnly.AppliedWorkers);
        Assert.Equal(cluster.Startup.Values.PollingIntervalSeconds, apiOnly.ActivePollingIntervalSeconds);

        await cluster.Remove(first);
        first = new Host("Worker", desired);
        await cluster.TwoRounds(api, first, second);
        var partial = await cluster.Status(desired);
        Assert.True(partial.CanEdit);
        Assert.True(partial.PendingRestart);
        Assert.Equal(2, partial.Workers);
        Assert.Equal(1, partial.AppliedWorkers);
        Assert.Null(partial.ActiveBatchSize);
        Assert.Null(partial.ActivePollingIntervalSeconds);

        await cluster.Remove(second);
        second = new Host("Worker", desired);
        await cluster.TwoRounds(api, first, second);
        var active = await cluster.Status(desired);
        Assert.True(active.CanEdit);
        Assert.False(active.PendingRestart);
        Assert.Equal(2, active.AppliedWorkers);
        Assert.Equal(36, active.ActiveBatchSize);
        Assert.Equal(8, active.ActivePollingIntervalSeconds);
    }

    [Fact]
    public async Task ExpiryAndPruningCannotTurnOneSurvivingWorkerIntoFullCoverage()
    {
        using var cluster = new Cluster("Api", "Worker", "Worker");
        var api = new Host("Api", cluster.Startup);
        var survivor = new Host("Worker", cluster.Startup);
        var lost = new Host("Worker", cluster.Startup);
        await cluster.TwoRounds(api, survivor, lost);
        cluster.Clock.Advance(60);
        await cluster.Report(api, survivor);
        cluster.Clock.Advance(29);
        Assert.True((await cluster.Status()).CanEdit);
        cluster.Clock.Advance(1);
        var expired = await cluster.Status();
        Assert.False(expired.CanEdit);
        Assert.Equal(3, expired.Expected);
        Assert.Equal(2, expired.Reporting);
        Assert.Equal(1, expired.Workers);
        Assert.Null(expired.ActiveBatchSize);
        Assert.Null(expired.ActivePollingIntervalSeconds);

        await cluster.TwoRounds(api, survivor);
        await using var db = cluster.Database.CreateContext();
        Assert.False(await db.SettingsHostObservations.AnyAsync(o => o.Id == lost.Id, Cancellation));
        Assert.False((await cluster.Status()).CanEdit);
        var replacement = new Host("Worker", cluster.Startup);
        await cluster.Report(api, survivor, replacement);
        Assert.False((await cluster.Status()).CanEdit);
        cluster.Clock.Advance(30);
        await cluster.Report(api, survivor, replacement);
        Assert.True((await cluster.Status()).CanEdit);
    }

    [Fact]
    public async Task SurplusHostRequiresFreshExactCoverageBeforeEditingResumes()
    {
        using var cluster = new Cluster("Api", "Worker");
        var api = new Host("Api", cluster.Startup);
        var worker = new Host("Worker", cluster.Startup);
        var extra = new Host("Worker", cluster.Startup);
        await cluster.TwoRounds(api, worker);
        Assert.True((await cluster.Status()).CanEdit);
        await cluster.TwoRounds(api, worker, extra);
        var surplus = await cluster.Status();
        Assert.False(surplus.CanEdit);
        Assert.Equal(3, surplus.Reporting);
        await cluster.Remove(extra);
        await cluster.Report(api, worker);
        Assert.False((await cluster.Status()).CanEdit);
        cluster.Clock.Advance(30);
        await cluster.Report(api, worker);
        Assert.True((await cluster.Status()).CanEdit);
    }

    [Fact]
    public async Task CorrectTotalWithTheWrongRoleCountsDoesNotAuthorizeChanges()
    {
        using var cluster = new Cluster("Api", "Worker", "Worker");
        await cluster.TwoRounds(new Host("Api", cluster.Startup), new Host("Api", cluster.Startup),
            new Host("Worker", cluster.Startup));
        var status = await cluster.Status();
        Assert.Equal(status.Expected, status.Reporting);
        Assert.False(status.CanEdit);
        Assert.Null(status.ActiveBatchSize);
    }

    [Theory]
    [InlineData("phrase")]
    [InlineData("locks")]
    [InlineData("inherited")]
    [InlineData("inventory")]
    [InlineData("features")]
    [InlineData("templates")]
    [InlineData("manage-groups")]
    [InlineData("import-groups")]
    public async Task IncompatibleHostBaselinesBlockEditingUntilReplacement(string mismatch)
    {
        using var cluster = new Cluster("Api", "Worker");
        var api = new Host("Api", cluster.Startup);
        var baseline = cluster.Startup.Baseline;
        var different = mismatch switch
        {
            "phrase" => baseline with { PhraseLanguage = "fr" },
            "locks" => baseline with { Locks = baseline.Locks.Add(SettingId.BatchSize) },
            "inherited" => baseline with { Values = baseline.Values with { DelayMinutes = 44 } },
            "templates" or "manage-groups" or "import-groups" => baseline with
            {
                Values = baseline.Values with
                {
                    Features = baseline.Values.Features.With(mismatch switch
                    {
                        "templates" => SettingId.FeatureTemplates,
                        "manage-groups" => SettingId.FeatureManageParticipantGroups,
                        _ => SettingId.FeatureImportParticipantGroups
                    }, true)
                }
            },
            "features" => baseline with
            {
                Values = baseline.Values with
                {
                    Features = baseline.Values.Features.With(SettingId.FeatureDispatchResults, false)
                }
            },
            _ => baseline with { ExpectedHosts = ["Api", "Worker", "Worker"] }
        };
        var worker = new Host("Worker", Snapshot(different));
        await cluster.TwoRounds(api, worker);
        var status = await cluster.Status();
        Assert.True(status.Drift);
        Assert.False(status.CanEdit);
        if (mismatch == "phrase")
        {
            SettingsChange[] english = [new(SettingId.EnabledLanguages, new(Languages: ["en"]))];
            Assert.Equal(api.Startup.Values.EnabledLanguages, worker.Startup.Values.EnabledLanguages);
            _ = SettingsResolver.Apply(api.Startup, english);
            var store = new EfSettingsStore(SettingsTestFactory.Audited(cluster.Database), baseline,
                cluster.Store(baseline, api.Id));
            var rejection = await Assert.ThrowsAsync<SettingsValidationException>(() =>
                store.CommitAsync(0, english, Cancellation));
            Assert.Equal("HOSTS", rejection.Code);
            Assert.Equal(0, (await store.ReadAsync(Cancellation)).Revision);
            Assert.Throws<SettingsValidationException>(() => SettingsResolver.Apply(worker.Startup, english));
        }

        await cluster.Remove(worker);
        var compatible = baseline with
        {
            ExpectedHosts = ["Worker", "Api"],
            Sources = baseline.Sources.SetItem(SettingId.BatchSize, SettingSource.File)
        };
        await cluster.TwoRounds(api, new Host("Worker", Snapshot(compatible)));
        var restored = await cluster.Status();
        Assert.False(restored.Drift);
        Assert.True(restored.CanEdit);
    }

    [Fact]
    public async Task VersionThreeWorkerPreventsWritingOverridesForTheNewGroupSwitches()
    {
        using var cluster = new Cluster("Api", "Worker");
        var api = new Host("Api", cluster.Startup);
        var worker = new Host("Worker", cluster.Startup);
        await cluster.TwoRounds(api, worker);
        Assert.True((await cluster.Status()).CanEdit);
        await using var db = cluster.Database.CreateContext();
        await db.SettingsHostObservations.Where(host => host.Id == worker.Id)
            .ExecuteUpdateAsync(b => b.SetProperty(h => h.CatalogVersion, 3), Cancellation);
        var status = await cluster.Status();
        Assert.True(status.Drift);
        Assert.False(status.CanEdit);
        var baseline = cluster.Startup.Baseline;
        var store = new EfSettingsStore(SettingsTestFactory.Audited(cluster.Database), baseline,
            cluster.Store(baseline, api.Id));
        foreach (var id in new[] { SettingId.FeatureManageParticipantGroups, SettingId.FeatureImportParticipantGroups })
        {
            var error = await Assert.ThrowsAsync<SettingsValidationException>(() =>
                store.CommitAsync(0, [new(id, new(Flag: true))], Cancellation));
            Assert.Equal("HOSTS", error.Code);
        }
        Assert.False(await db.ApplicationSettings.AnyAsync(Cancellation));
        Assert.False(await db.AuditEvents.AnyAsync(Cancellation));
    }

    [Fact]
    public async Task IncompatibleCatalogVersionBlocksEditing()
    {
        using var cluster = new Cluster("All");
        await cluster.TwoRounds(new Host("All", cluster.Startup));
        await using var db = cluster.Database.CreateContext();
        await db.SettingsHostObservations.ExecuteUpdateAsync(
            b => b.SetProperty(h => h.CatalogVersion, SettingsHostStatus.CatalogVersion + 1), Cancellation);
        var status = await cluster.Status();
        Assert.True(status.Drift);
        Assert.False(status.CanEdit);
    }

    private static SettingsSnapshot Snapshot(SettingsBaseline baseline) =>
        SettingsResolver.Resolve(baseline, 0, ImmutableDictionary<SettingId, SettingValue>.Empty);

    private sealed record Host(string Role, SettingsSnapshot Startup)
    {
        public Guid Id { get; } = Guid.NewGuid();
    }

    private sealed class ManualClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(int seconds) => _now = _now.AddSeconds(seconds);
    }

    private sealed class Cluster(params string[] roles) : IDisposable
    {
        public SqliteTestDatabase Database { get; } = SqliteTestDatabase.Create();
        public SettingsSnapshot Startup { get; } = Snapshot(SettingsBaseline.Default with { ExpectedHosts = [.. roles] });
        public ManualClock Clock { get; } = new();

        private Guid? _localProcessId;

        public SettingsHostStore Store(SettingsBaseline baseline, Guid? processId = null) =>
            new(new SettingsTestFactory(() => Database.CreateContext()), baseline, Clock, processId);

        public async Task Report(params Host[] hosts)
        {
            foreach (var host in hosts)
            {
                var store = Store(host.Startup.Baseline, host.Id);
                await store.HeartbeatAsync(host.Id, host.Role, host.Startup, Cancellation);
                if (host.Role is "Api" or "All")
                    _localProcessId = store.ProcessId;
            }
        }

        public async Task TwoRounds(params Host[] hosts)
        {
            await Report(hosts);
            Clock.Advance(30);
            await Report(hosts);
        }

        public Task<SettingsHostStatus> Status(SettingsSnapshot? desired = null) =>
            Store(Startup.Baseline, _localProcessId).StatusAsync(desired ?? Startup, Cancellation);

        public async Task Remove(Host host)
        {
            await Store(host.Startup.Baseline, host.Id).RemoveAsync(host.Id, Cancellation);
            if (_localProcessId == host.Id)
                _localProcessId = null;
        }

        public void Dispose() => Database.Dispose();
    }
}
