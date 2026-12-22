using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Interceptors;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ExpirationEnqueueTests
{
    private static JobEnqueueService Producer(RefTestManagementContext db) =>
        new(db, new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider()),
            NullLogger<JobEnqueueService>.Instance);

    // Both producers must pass the initial read before either is allowed to insert.
    private sealed class InsertBarrier : SaveChangesInterceptor
    {
        private int _arrivals;
        private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _arrivals) == 2) _ready.TrySetResult();
            await _ready.Task.WaitAsync(TimeSpan.FromSeconds(10), cancellationToken);
            return result;
        }
    }

    [Fact]
    public async Task ConcurrentProducersShareOneClaimWithoutPoisoningTheLosingContext()
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.sqlite");
        try
        {
            var options = new DbContextOptionsBuilder<RefTestManagementContext>()
                .UseSqlite($"Data Source={path};Pooling=False")
                .AddInterceptors(new ConcurrencyTokenInterceptor())
                .Options;
            await using var db = new RefTestManagementContext(options);
            await db.Database.EnsureCreatedAsync(TestContext.Current.CancellationToken);
            await RaceAsync(options, TestContext.Current.CancellationToken);
        }
        finally
        {
            File.Delete(path);
        }
    }

    internal static async Task RaceAsync(DbContextOptions<RefTestManagementContext> options, CancellationToken ct)
    {
        var gated = new DbContextOptionsBuilder<RefTestManagementContext>(options)
            .AddInterceptors(new InsertBarrier()).Options;
        await using var a = new RefTestManagementContext(gated);
        await using var b = new RefTestManagementContext(gated);
        var payload = new RefTestExpirationPayload(Guid.NewGuid(), RefTestExpirationAction.AutoComplete, 1);
        await Task.WhenAll(
            Producer(a).EnqueueRefTestExpirationAsync(payload, cancellationToken: ct),
            Producer(b).EnqueueRefTestExpirationAsync(payload, cancellationToken: ct));
        Assert.False(a.ChangeTracker.HasChanges());
        Assert.False(b.ChangeTracker.HasChanges());
        var id = await a.Jobs.Where(j => j.RefTestId == payload.RefTestId).Select(j => j.Id).SingleAsync(ct);
        var store = new EfJobQueueStore(a, NullLogger<EfJobQueueStore>.Instance);
        var other = new EfJobQueueStore(b, NullLogger<EfJobQueueStore>.Instance);
        var lease = TimeSpan.FromMinutes(1);
        var claimed = await store.ClaimJobAsync(id, 3, lease, ct);
        Assert.NotNull(claimed);
        Assert.Null(await other.ClaimJobAsync(id, 3, lease, ct));
        claimed.MarkAsCompleted();
        await a.SaveChangesAsync(ct);
        await Producer(b).EnqueueRefTestExpirationAsync(payload, cancellationToken: ct);
        Assert.Equal(2, await b.Jobs.CountAsync(j => j.RefTestId == payload.RefTestId, ct));
    }

    [Fact]
    public async Task ScopeIncludesVersionAndActionAndHonorsStagedWritesAndFailureBackoff()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var context = db.CreateContext();
        var producer = Producer(context);
        var payload = new RefTestExpirationPayload(Guid.NewGuid(), RefTestExpirationAction.AutoComplete, 1);
        await Assert.ThrowsAsync<ArgumentException>(() => producer.EnqueueRefTestExpirationAsync(
            payload with { ObservedVersion = null }, cancellationToken: ct));
        for (var n = 0; n < 2; n++)
            await producer.EnqueueRefTestExpirationAsync(payload, saveChanges: false, cancellationToken: ct);
        var first = Assert.Single(context.Jobs.Local);
        Assert.Empty(await context.Jobs.ToListAsync(ct));
        await context.SaveChangesAsync(ct);
        first.MarkAsFailed("transient", 2);
        await context.SaveChangesAsync(ct);
        await producer.EnqueueRefTestExpirationAsync(payload, cancellationToken: ct);
        Assert.Single(await context.Jobs.ToListAsync(ct));
        first.MarkAsFailed("terminal", 2);
        await context.SaveChangesAsync(ct);
        await producer.EnqueueRefTestExpirationAsync(payload, cancellationToken: ct);
        Assert.Single(await context.Jobs.ToListAsync(ct));
        await producer.EnqueueRefTestExpirationAsync(payload with { ObservedVersion = 2 }, cancellationToken: ct);
        await producer.EnqueueRefTestExpirationAsync(payload with { ObservedVersion = 3 }, cancellationToken: ct);
        await producer.EnqueueRefTestExpirationAsync(payload with { Action = RefTestExpirationAction.MarkAsExpired },
            cancellationToken: ct);
        Assert.Equal(3, await context.Jobs.CountAsync(j => j.ActiveExpirationKey != null, ct));
        await context.Jobs.Where(j => j.Id == first.Id).ExecuteUpdateAsync(
            setters => setters.SetProperty(j => j.CompletedAt, DateTime.UtcNow.AddMinutes(-6)), ct);
        await producer.EnqueueRefTestExpirationAsync(payload, cancellationToken: ct);
        Assert.Equal(4, await context.Jobs.CountAsync(j => j.ActiveExpirationKey != null, ct));
    }

    [Fact]
    public async Task UnrelatedStorageErrorsAreNotHandledAsDuplicateWork()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var context = db.CreateContext();
        await context.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER stop_write BEFORE INSERT ON Jobs BEGIN SELECT RAISE(FAIL, 'fixture'); END;", ct);
        var payload = new RefTestExpirationPayload(Guid.NewGuid(), RefTestExpirationAction.AutoComplete, 1);
        await Assert.ThrowsAsync<DbUpdateException>(() =>
            Producer(context).EnqueueRefTestExpirationAsync(payload, cancellationToken: ct));
        Assert.Empty(await context.Jobs.ToListAsync(ct));
    }

    [Theory]
    [InlineData("success")]
    [InlineData("cancel")]
    [InlineData("failure")]
    [InlineData("permanent")]
    [InlineData("exhausted")]
    public void KeySurvivesLeaseRecoveryAndRetryUntilTerminal(string outcome)
    {
        var job = Job.CreateExpiration(Guid.NewGuid(), 1, 1, "{}");
        var key = job.ActiveExpirationKey;
        Assert.NotNull(key);
        job.MarkAsProcessing(TimeSpan.Zero);
        job.MarkAsProcessing(TimeSpan.Zero);
        job.MarkAsFailed("retry", 3);
        Assert.Equal(key, job.ActiveExpirationKey);
        job.MarkAsProcessing(TimeSpan.Zero);
        switch (outcome)
        {
            case "success": job.MarkAsCompleted(); break;
            case "cancel": job.Cancel("reset"); break;
            case "failure": job.MarkAsFailed("failed", 3); break;
            case "permanent": job.MarkAsPermanentlyFailed("failed"); break;
            case "exhausted": Assert.True(job.MarkAsFailedAfterAttemptsExhausted(DateTime.UtcNow, 3, "lease")); break;
        }
        Assert.Null(job.ActiveExpirationKey);
    }
}
