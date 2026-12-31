using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class SettingsRuntimeTests
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task TwoApisAndAWorkerReadTheNextRevisionOnlyAtTheNextOperation()
    {
        using var database = SqliteTestDatabase.Create();
        var baseline = SettingsBaseline.Default with { ExpectedHosts = ["Api", "Api", "Worker"] };
        EfSettingsStore OpenStore() => new(SettingsTestFactory.Audited(database), baseline);
        var api = OpenStore();
        var replica = OpenStore();
        var worker = OpenStore();
        var firstRequest = new EffectiveSettingsReader(api);
        var otherRequest = new EffectiveSettingsReader(replica);
        var runningJob = new EffectiveSettingsReader(worker);
        var first = await firstRequest.ReadAsync(Cancellation);
        var other = await otherRequest.ReadAsync(Cancellation);
        var job = await runningJob.ReadAsync(Cancellation);
        Assert.Equal(0, first.Revision);
        Assert.Equal(0, other.Revision);
        Assert.Equal(0, job.Revision);

        await api.CommitAsync(0,
            [new(SettingId.ScheduledDelayMinutes, new(Number: 17)), new(SettingId.BatchSize, new(Number: 35))],
            Cancellation);

        Assert.Same(first, await firstRequest.ReadAsync(Cancellation));
        Assert.Same(other, await otherRequest.ReadAsync(Cancellation));
        Assert.Same(job, await runningJob.ReadAsync(Cancellation));
        Assert.Equal(baseline.Values.DelayMinutes, job.Values.DelayMinutes);
        foreach (var store in new[] { api, replica, worker })
        {
            var next = await new EffectiveSettingsReader(store).ReadAsync(Cancellation);
            Assert.Equal(1, next.Revision);
            Assert.Equal(17, next.Values.DelayMinutes);
            Assert.Equal(35, next.Values.BatchSize);
        }
    }

    [Fact]
    public async Task ParallelConsumersOfOneRequestShareOneInFlightRead()
    {
        using var database = SqliteTestDatabase.Create();
        var store = new PendingRead();
        var reader = new EffectiveSettingsReader(store);
        var first = reader.ReadAsync(Cancellation);
        var second = reader.ReadAsync(Cancellation);
        var snapshot = await new EfSettingsStore(SettingsTestFactory.Audited(database), SettingsBaseline.Default)
            .ReadAsync(Cancellation);
        store.Complete(snapshot);
        Assert.Same(snapshot, await first);
        Assert.Same(snapshot, await second);
        Assert.Equal(1, store.ReadCount);
    }

    [Fact]
    public async Task InvalidStorageBlocksNewWorkButPinnedWorkFinishesAndANewScopeCanRecover()
    {
        using var database = SqliteTestDatabase.Create();
        var store = new EfSettingsStore(SettingsTestFactory.Audited(database), SettingsBaseline.Default);
        await store.CommitAsync(0, [new(SettingId.ScheduledDelayMinutes, new(Number: 24))], Cancellation);
        var runningJob = new EffectiveSettingsReader(store);
        var pinned = await runningJob.ReadAsync(Cancellation);
        await using var db = database.CreateContext();
        var payload = await db.ApplicationSettings.Select(x => x.Payload).SingleAsync(Cancellation);
        await db.ApplicationSettings.ExecuteUpdateAsync(b => b.SetProperty(s => s.Payload, "invalid"), Cancellation);

        Assert.Same(pinned, await runningJob.ReadAsync(Cancellation));
        Assert.Equal(24, pinned.Values.DelayMinutes);
        await Assert.ThrowsAsync<SettingsValidationException>(() =>
            new EffectiveSettingsReader(store).ReadAsync(Cancellation));

        await db.ApplicationSettings.ExecuteUpdateAsync(b => b.SetProperty(s => s.Payload, payload), Cancellation);
        var recovered = await new EffectiveSettingsReader(store).ReadAsync(Cancellation);
        Assert.Equal(1, recovered.Revision);
        Assert.Equal(24, recovered.Values.DelayMinutes);
    }

    [Fact]
    public async Task CancellationIsPropagatedToThePendingStoreRead()
    {
        var reader = new EffectiveSettingsReader(new PendingRead());
        using var source = CancellationTokenSource.CreateLinkedTokenSource(Cancellation);
        var pending = reader.ReadAsync(source.Token);
        await source.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            pending.WaitAsync(TimeSpan.FromSeconds(2), Cancellation));
    }

    private sealed class PendingRead : ISettingsStore
    {
        private readonly TaskCompletionSource<SettingsSnapshot> _pending =
            new(TaskCreationOptions.RunContinuationsAsynchronously);
        public int ReadCount { get; private set; }
        public void Complete(SettingsSnapshot snapshot) => _pending.SetResult(snapshot);

        public Task<SettingsSnapshot> ReadAsync(CancellationToken ct)
        {
            ReadCount++;
            return _pending.Task.WaitAsync(ct);
        }

        public Task<SettingsSnapshot> CommitAsync(long expectedRevision, IReadOnlyList<SettingsChange> changes,
            CancellationToken ct) => throw new NotSupportedException();
    }
}
