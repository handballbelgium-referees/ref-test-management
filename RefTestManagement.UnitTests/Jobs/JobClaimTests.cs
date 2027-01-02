using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>
/// Covers <see cref="EfJobQueueStore.ClaimJobAsync"/> against a real database.
/// </summary>
/// <remarks>
/// These run against SQLite rather than a fake because the whole point of the claim is that the
/// database — not the application — decides who wins. A test that does not execute SQL cannot say
/// anything about that.
/// </remarks>
public class JobClaimTests
{
    private static readonly TimeSpan LockDuration = TimeSpan.FromMinutes(5);
    private const int MaxAttempts = 3;

    private static EfJobQueueStore Store(RefTestManagementContext context) =>
        new(context, NullLogger<EfJobQueueStore>.Instance);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PauseBeforeOrAfterReclaimPreservesDueDateAndRetryBudget(bool pausedAtPoll)
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var now = DateTime.UtcNow;
        var job = Job.Create(JobType.InvitationEmail, "{}", now: now.AddHours(-2));
        job.MarkAsProcessing(LockDuration, now.AddHours(-2));
        job.MarkAsFailed("retry", MaxAttempts);
        job.MarkAsProcessing(LockDuration, now.AddHours(-1));
        db.Jobs.Add(job);
        await db.SaveChangesAsync(ct);

        var queue = Store(db);
        var max = pausedAtPoll ? 2 : 3;
        JobType[] paused = pausedAtPoll ? [job.JobType] : [];
        Assert.Empty(await queue.FailExpiredFinalAttemptJobsAsync(now, max, 1, ct, paused));
        var candidates = await queue.GetReadyJobIdsAsync(now, max, 1, ct, paused, maintenance: pausedAtPoll);
        Assert.Equal(job.Id, Assert.Single(candidates));
        var current = await queue.ClaimJobAsync(job.Id, max, LockDuration, ct, maintenance: pausedAtPoll);
        Assert.NotNull(current);
        Assert.True(current.Reclaimed);
        Assert.Equal(pausedAtPoll ? 1 : 2, current.Attempts);
        // Even a mid-poll resume cannot authorize handoff during the maintenance pass.
        Assert.False(await FeatureDispatchPolicy.AllowAsync(current,
            pausedAtPoll ? FeatureCreationTests.Access() : null, now, ct));
        await queue.SaveChangesAsync(ct);
        Assert.Equal(1, current.Attempts);
        Assert.Equal(now.AddHours(-2), current.ExecuteAfter);
        Assert.Equal(JobDisposition.Held, current.Disposition);
        Assert.Empty(await queue.GetReadyJobIdsAsync(now, max, 1, ct, [job.JobType], maintenance: true));
        Assert.Null(await queue.ClaimJobAsync(job.Id, max, LockDuration, ct, maintenance: true));

        var resumed = await queue.ClaimJobAsync(job.Id, max, LockDuration, ct);
        Assert.NotNull(resumed);
        Assert.False(resumed.Reclaimed);
        Assert.Equal(1, resumed.Attempts);
        Assert.Null(resumed.HeldUntil);
        Assert.True(await FeatureDispatchPolicy.AllowAsync(resumed, FeatureCreationTests.Access(), now, ct));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyUnprovenAttemptRequiresReconciliationEvenWhenPaused(bool paused)
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        var id = await SeedPendingJobAsync(database);
        await using var db = database.CreateContext();
        await db.Jobs.Where(j => j.Id == id).ExecuteUpdateAsync(s => s.SetProperty(j => j.Attempts, 1), ct);
        using var capture = new DiagnosticCapture();
        using var factory = LoggerFactory.Create(b => b.AddProvider(capture));
        var queue = new EfJobQueueStore(db, factory.CreateLogger<EfJobQueueStore>());
        Assert.Null(await queue.ClaimJobAsync(id, MaxAttempts, LockDuration, ct, maintenance: paused));
        var stored = await db.Jobs.AsNoTracking().SingleAsync(ct);
        Assert.Equal(JobStatus.Failed, stored.Status);
        Assert.Equal(JobDisposition.ReconciliationRequired, stored.Disposition);
        Assert.Equal("DISPATCH_UNCERTAIN", stored.ErrorMessage);
        Assert.False(capture.Leaked);
        var entry = Assert.Single(capture.Entries);
        Assert.Equal(93804, entry.Id.Id);
        Assert.Equal(JobDiagnosticCode.DispatchUncertain, entry.Fields["Code"]);
        Assert.Equal("ReviewRequired", entry.Fields["Outcome"]);
        Assert.False(entry.Rendered.Contains(id.ToString(), StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(DispatchState.Reserved)]
    [InlineData(DispatchState.Uncertain)]
    public async Task InterruptedHandoffIsNeverClaimedForAnotherDelivery(DispatchState state)
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var now = DateTime.UtcNow.AddHours(-1);
        var job = Job.Create(JobType.ApprovalNotificationEmail, "{}", now: now);
        job.MarkAsProcessing(LockDuration, now);
        job.ProtectRecipientKey("opaque-binding");
        var receipt = MailDispatchReceipt.Create(job.Id, new string('A', 64), now);
        receipt.Transition(DispatchState.Reserved, now);
        if (state == DispatchState.Uncertain)
            receipt.Transition(state, now);
        db.AddRange(job, receipt);
        await db.SaveChangesAsync(ct);
        Assert.Null(await Store(db).ClaimJobAsync(job.Id, 1, LockDuration, ct, maintenance: true));
        Assert.Equal(JobDisposition.ReconciliationRequired, job.Disposition);
        Assert.Equal(state, (await db.MailDispatchReceipts.AsNoTracking().SingleAsync(ct)).State);
        Assert.Equal(0, job.Attempts);
    }

    [Fact]
    public async Task CancellationClearsARecipientBindingFrozenOutsideTheTrackedClaim()
    {
        using var database = SqliteTestDatabase.Create();
        var ct = TestContext.Current.CancellationToken;
        var id = await SeedPendingJobAsync(database);
        await using var db = database.CreateContext();
        var queue = Store(db);
        var job = await queue.ClaimJobAsync(id, MaxAttempts, LockDuration, ct);
        Assert.NotNull(job);
        await db.Jobs.Where(j => j.Id == id)
            .ExecuteUpdateAsync(s => s.SetProperty(j => j.ProtectedRecipientKey, "opaque-binding"), ct);
        Assert.Null(job.ProtectedRecipientKey);
        job.RetireDelivery(JobDisposition.Obsolete, DateTime.UtcNow);
        await queue.SaveChangesAsync(ct);
        Assert.Null((await db.Jobs.AsNoTracking().SingleAsync(ct)).ProtectedRecipientKey);
    }

    private static async Task<Guid> SeedPendingJobAsync(SqliteTestDatabase database)
    {
        await using var context = database.CreateContext();
        var job = Job.Create(JobType.InvitationEmail, "{}");
        context.Jobs.Add(job);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        return job.Id;
    }

    [Fact]
    public async Task ClaimingAPendingJobSucceedsAndLocksIt()
    {
        using var database = SqliteTestDatabase.Create();
        var jobId = await SeedPendingJobAsync(database);

        await using var context = database.CreateContext();
        var claimed = await Store(context).ClaimJobAsync(
            jobId, MaxAttempts, LockDuration, TestContext.Current.CancellationToken);

        Assert.NotNull(claimed);
        Assert.Equal(JobStatus.Processing, claimed.Status);
        Assert.NotNull(claimed.LockedUntil);
        Assert.True(claimed.LockedUntil > DateTime.UtcNow);
    }

    /// <summary>
    /// The reason this work package exists: before the claim was a single statement, two instances
    /// could both read a Pending job and both send its email.
    /// </summary>
    [Fact]
    public async Task OnlyOneOfTwoConcurrentWorkersCanClaimTheSameJob()
    {
        using var database = SqliteTestDatabase.Create();
        var jobId = await SeedPendingJobAsync(database);

        await using var firstWorker = database.CreateContext();
        await using var secondWorker = database.CreateContext();

        var firstClaim = await Store(firstWorker).ClaimJobAsync(
            jobId, MaxAttempts, LockDuration, TestContext.Current.CancellationToken);
        var secondClaim = await Store(secondWorker).ClaimJobAsync(
            jobId, MaxAttempts, LockDuration, TestContext.Current.CancellationToken);

        Assert.NotNull(firstClaim);
        Assert.Null(secondClaim);
    }

    [Fact]
    public async Task AJobWhoseLockHasExpiredIsReclaimable()
    {
        using var database = SqliteTestDatabase.Create();
        var jobId = await SeedPendingJobAsync(database);

        await using var context = database.CreateContext();
        var store = Store(context);
        await store.ClaimJobAsync(jobId, MaxAttempts, LockDuration, TestContext.Current.CancellationToken);

        // Stand in for a worker that died holding the lock.
        await context.Jobs
            .Where(j => j.Id == jobId)
            .ExecuteUpdateAsync(
                s => s.SetProperty(j => j.LockedUntil, DateTime.UtcNow.AddMinutes(-1)),
                TestContext.Current.CancellationToken);

        var reclaimed = await store.ClaimJobAsync(
            jobId, MaxAttempts, LockDuration, TestContext.Current.CancellationToken);

        Assert.NotNull(reclaimed);
    }

    /// <summary>
    /// The conditional attempt increment is the one part of the claim that is easy to mistranslate,
    /// because it has to read the status as it was before the same statement overwrote it.
    /// </summary>
    [Fact]
    public async Task ReclaimingAStrandedJobSpendsAnAttemptButAFirstClaimDoesNot()
    {
        using var database = SqliteTestDatabase.Create();
        var jobId = await SeedPendingJobAsync(database);

        await using var context = database.CreateContext();
        var store = Store(context);

        var firstClaim = await store.ClaimJobAsync(
            jobId, MaxAttempts, LockDuration, TestContext.Current.CancellationToken);
        Assert.Equal(0, firstClaim!.Attempts);

        await context.Jobs
            .Where(j => j.Id == jobId)
            .ExecuteUpdateAsync(
                s => s.SetProperty(j => j.LockedUntil, DateTime.UtcNow.AddMinutes(-1)),
                TestContext.Current.CancellationToken);

        var reclaim = await store.ClaimJobAsync(
            jobId, MaxAttempts, LockDuration, TestContext.Current.CancellationToken);

        Assert.Equal(1, reclaim!.Attempts);
    }

    /// <summary>
    /// Without this bound a job that strands on every pass would be retried forever.
    /// </summary>
    [Fact]
    public async Task AJobThatHasSpentItsAttemptsIsNotClaimable()
    {
        using var database = SqliteTestDatabase.Create();
        var jobId = await SeedPendingJobAsync(database);

        await using var context = database.CreateContext();
        await context.Jobs
            .Where(j => j.Id == jobId)
            .ExecuteUpdateAsync(
                s => s.SetProperty(j => j.Attempts, MaxAttempts),
                TestContext.Current.CancellationToken);

        var claimed = await Store(context).ClaimJobAsync(
            jobId, MaxAttempts, LockDuration, TestContext.Current.CancellationToken);

        Assert.Null(claimed);
    }

    [Fact]
    public async Task AJobScheduledForTheFutureIsNotClaimable()
    {
        using var database = SqliteTestDatabase.Create();

        Guid jobId;
        await using (var seedContext = database.CreateContext())
        {
            var job = Job.Create(JobType.ResultEmail, "{}", DateTime.UtcNow.AddHours(1));
            seedContext.Jobs.Add(job);
            await seedContext.SaveChangesAsync(TestContext.Current.CancellationToken);
            jobId = job.Id;
        }

        await using var context = database.CreateContext();
        var claimed = await Store(context).ClaimJobAsync(
            jobId, MaxAttempts, LockDuration, TestContext.Current.CancellationToken);

        Assert.Null(claimed);
    }

    [Fact]
    public async Task ACancelledJobIsNotClaimable()
    {
        using var database = SqliteTestDatabase.Create();
        var jobId = await SeedPendingJobAsync(database);

        await using (var cancelContext = database.CreateContext())
        {
            var job = await cancelContext.Jobs.FirstAsync(
                j => j.Id == jobId, TestContext.Current.CancellationToken);
            job.Cancel("no longer needed");
            await cancelContext.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await using var context = database.CreateContext();
        var claimed = await Store(context).ClaimJobAsync(
            jobId, MaxAttempts, LockDuration, TestContext.Current.CancellationToken);

        Assert.Null(claimed);
    }
}
