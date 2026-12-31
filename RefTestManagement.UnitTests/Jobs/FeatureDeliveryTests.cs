using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class FeatureDeliveryTests
{
    private sealed class Factory(SqliteTestDatabase database) : IDbContextFactory<RefTestManagementContext>
    {
        public RefTestManagementContext CreateDbContext() => database.CreateContext();
    }

    internal static MailDispatchReceiptStore Receipts(SqliteTestDatabase database, TimeProvider? clock = null) =>
        new(new Factory(database), new EphemeralDataProtectionProvider(), clock);

    private static ServiceProvider SharedRing(SqliteTestDatabase database)
    {
        var services = new ServiceCollection();
        services.AddScoped(_ => database.CreateContext());
        services.AddDataProtection().SetApplicationName("RefTestManagement")
            .PersistKeysToDbContext<RefTestManagementContext>();
        return services.BuildServiceProvider();
    }

    private static async Task<Job> ClaimAsync(RefTestManagementContext context, CancellationToken ct)
    {
        var job = Job.Create(JobType.ApprovalNotificationEmail, "{}");
        job.MarkAsProcessing(TimeSpan.FromMinutes(5));
        context.Jobs.Add(job);
        await context.SaveChangesAsync(ct);
        return job;
    }

    private static Task<bool> AllowAsync(string _, CancellationToken ct) => Task.FromResult(true);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PartialDeliveryFreezesTheSetAndRecoversOnlyUsingTheOriginalKey(bool shared)
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        List<string> accepted = [];
        await using (var first = database.CreateContext())
        using (var provider = SharedRing(database))
        {
            var job = await ClaimAsync(first, ct);
            var due = job.ExecuteAfter;
            var store = new MailDispatchReceiptStore(new Factory(database),
                provider.GetRequiredService<IDataProtectionProvider>());
            var sent = await store.DispatchAsync(job,
                ["one@example.invalid", "ONE@example.invalid", "two@example.invalid", "removed@example.invalid"],
                async (address, gate, token) =>
                {
                    if (!await gate(token))
                        return false;
                    // Even a process death at this point must leave all original slots durable.
                    var slots = await first.MailDispatchReceipts.AsNoTracking().ToListAsync(token);
                    Assert.Equal(3, slots.Count);
                    Assert.Single(slots, slot => slot.State == DispatchState.Reserved);
                    Assert.All(slots, slot => Assert.Matches("^[A-F0-9]{64}$", slot.Slot));
                    accepted.Add(address);
                    return true;
                }, (_, _) =>
                {
                    if (accepted.Count == 0)
                        return Task.FromResult(true);
                    job.Hold(DateTime.UtcNow.AddMinutes(1));
                    return Task.FromResult(false);
                }, ct);
            Assert.False(sent);
            Assert.Equal(JobDisposition.Held, job.Disposition);
            Assert.Equal(due, job.ExecuteAfter);
            Assert.Equal(0, job.Attempts);
            await first.SaveChangesAsync(ct);
            Assert.Equal("one@example.invalid", Assert.Single(accepted));
            var now = DateTimeOffset.UtcNow;
            provider.GetRequiredService<IKeyManager>().CreateNewKey(now, now.AddDays(90));
        }

        using var restarted = SharedRing(database);
        await using var worker = database.CreateContext();
        var resumed = await worker.Jobs.SingleAsync(ct);
        resumed.MarkAsProcessing(TimeSpan.FromMinutes(5));
        await worker.SaveChangesAsync(ct);
        var next = shared
            ? new MailDispatchReceiptStore(new Factory(database), restarted.GetRequiredService<IDataProtectionProvider>())
            : Receipts(database);
        var complete = await next.DispatchAsync(resumed,
            ["new@example.invalid", "One@example.invalid", "two@example.invalid"],
            async (address, gate, token) =>
            {
                if (!await gate(token))
                    return false;
                accepted.Add(address);
                return true;
            }, AllowAsync, ct);
        Assert.Equal(shared, complete);
        var receipts = await worker.MailDispatchReceipts.ToListAsync(ct);
        Assert.Equal(3, receipts.Count);
        if (shared)
        {
            Assert.Equal(["one@example.invalid", "two@example.invalid"], accepted);
            Assert.Equal(2, receipts.Count(r => r.State == DispatchState.Accepted));
            Assert.Single(receipts, r => r.State == DispatchState.Retired);
        }
        else
        {
            Assert.Single(accepted);
            Assert.Equal(JobDisposition.ReconciliationRequired, resumed.Disposition);
        }
    }

    [Fact]
    public async Task AbandonedReservationAndLostResponseNeverAllowAnotherHandoff()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var first = database.CreateContext();
        var job = await ClaimAsync(first, ct);
        var store = Receipts(database);
        var handoffs = 0;
        bool? secondSend = null;
        JobDisposition? recoveryDisposition = null;
        var delivered = await store.DispatchAsync(job, ["one@example.invalid"],
            async (_, gate, token) =>
            {
                if (!await gate(token))
                    return false;
                handoffs++;
                await using var recovery = database.CreateContext();
                var reclaimed = await recovery.Jobs.SingleAsync(token);
                reclaimed.MarkAsProcessing(TimeSpan.FromMinutes(5));
                await recovery.SaveChangesAsync(token);
                secondSend = await store.DispatchAsync(reclaimed, ["one@example.invalid"],
                    (_, _, _) => { handoffs++; return Task.FromResult(true); }, AllowAsync, token);
                recoveryDisposition = reclaimed.Disposition;
                throw new HttpRequestException();
            }, AllowAsync, ct);
        Assert.False(delivered);
        Assert.False(secondSend);
        Assert.Equal(JobDisposition.ReconciliationRequired, recoveryDisposition);
        Assert.Equal(1, handoffs);
        Assert.Equal(JobDisposition.ReconciliationRequired, job.Disposition);
        Assert.Equal(DispatchState.Uncertain, (await first.MailDispatchReceipts.SingleAsync(ct)).State);
    }

    [Fact]
    public async Task ReclaimedWorkerCannotReserveAnotherSlotBetweenRecipientChecks()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var first = database.CreateContext();
        var job = await ClaimAsync(first, ct);
        var store = Receipts(database);
        var handoffs = 0;
        async Task<bool> SendAsync(string address, Func<CancellationToken, Task<bool>> gate, CancellationToken token)
        {
            if (handoffs == 1)
            {
                await using var other = database.CreateContext();
                var reclaimed = await other.Jobs.SingleAsync(token);
                reclaimed.MarkAsProcessing(TimeSpan.FromMinutes(5));
                await other.SaveChangesAsync(token);
            }
            if (!await gate(token))
                return false;
            handoffs++;
            return true;
        }

        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() =>
            store.DispatchAsync(job, ["one@example.invalid", "two@example.invalid"], SendAsync, AllowAsync, ct));
        Assert.Equal(1, handoffs);
        var slots = await first.MailDispatchReceipts.AsNoTracking().ToListAsync(ct);
        Assert.Single(slots, slot => slot.State == DispatchState.Accepted);
        Assert.Single(slots, slot => slot.State == DispatchState.Ready);
    }

    [Fact]
    public async Task AConfirmedRejectionRetriesOnlyTheRejectedSlot()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var context = database.CreateContext();
        var job = await ClaimAsync(context, ct);
        var store = Receipts(database);
        string[] recipients = ["one@example.invalid", "two@example.invalid"];
        List<string> calls = [];
        async Task<bool> SendAsync(string address, Func<CancellationToken, Task<bool>> gate, CancellationToken token)
        {
            if (!await gate(token))
                return false;
            calls.Add(address);
            return calls.Count != 1;
        }
        var failure = await Assert.ThrowsAsync<EmailException>(() =>
            store.DispatchAsync(job, recipients, SendAsync, AllowAsync, ct));
        Assert.True(failure.ConfirmedRejection);
        Assert.True(await store.DispatchAsync(job, recipients, SendAsync, AllowAsync, ct));
        Assert.Equal([recipients[0], recipients[1], recipients[0]], calls);
        Assert.All(await context.MailDispatchReceipts.ToListAsync(ct), slot =>
            Assert.Equal(DispatchState.Accepted, slot.State));
    }
}
