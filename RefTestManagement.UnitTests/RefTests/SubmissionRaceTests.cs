using Handball.Belgium.RefTestManagement.Hosting.BackgroundServices;
using Handball.Belgium.RefTestManagement.Infrastructure.IhfRules;
using Microsoft.Extensions.DependencyInjection;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Lifecycle;
using Handball.Belgium.RefTestManagement.Api.Graphql.Queries;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Queries;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class SubmissionRaceTests
{
    private sealed class Clock(DateTime now) : TimeProvider
    {
        public DateTime Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private sealed class Factory(SqliteTestDatabase db) : IDbContextFactory<RefTestManagementContext>
    {
        public RefTestManagementContext CreateDbContext() => db.CreateContext();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task RedirectCanOnlyQuarantineTheOwnedReservation(bool api, bool lost)
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var a = db.CreateContext();
        await using var b = db.CreateContext();
        var title = RefTestTitle.Create("Timing");
        var start = DateTime.UtcNow.AddMinutes(-2);
        var clock = new Clock(start.AddMinutes(1));
        var test = RefTest.Create(title.Id, "Test", "Fixture", "test@example.invalid", 2, 30,
            ["q1", "q2"], false, true, now: start);
        var token = test.GetIssuedToken();
        test.AcceptPrivacyNotice("1.0", start);
        test.Start("1.0", start);
        a.AddRange(title, test);
        await a.SaveChangesAsync(ct);
        var protection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        var sessions = new RefTestSessionTokenService(new EphemeralDataProtectionProvider(), clock);
        var (events, recorder) = CompleteRefTestHandlerTests.Recorder.Create();
        var calls = 0;
        var bank = new CompleteRefTestHandlerTests.FakeScoring(async () =>
        {
            calls++;
            if (lost)
                await b.Jobs.ExecuteUpdateAsync(set => set.SetProperty(j => j.Version, j => j.Version + 1), ct);
            throw new ScoringRedirectException();
        });
        if (api)
        {
            var error = await Record.ExceptionAsync(() => RefTestLifecycleMutations.CompleteRefTestAsync(
                new(token, ["a1"], "en"), a, bank,
                new JobEnqueueService(a, protection, NullLogger<JobEnqueueService>.Instance, clock),
                new EmailConfiguration(), CompleteRefTestHandlerTests.Rules, events, sessions, ct, clock));
            if (lost) Assert.IsType<ExpirationClaimLostException>(error);
            else Assert.IsType<InvalidRefTestStatusException>(error);
        }
        else
        {
            var claim = await SubmissionStore.ReserveAsync(a, test, ["a1"], "en", clock,
                TimeSpan.FromSeconds(1), ct);
            var queue = new EfJobQueueStore(b, NullLogger<EfJobQueueStore>.Instance);
            var owner = await queue.ClaimJobAsync(claim.Id, 3, TimeSpan.FromMinutes(1), ct);
            Assert.NotNull(owner);
            clock.Now = owner.LockedUntil!.Value.AddSeconds(-34);
            var handler = new RefTestExpirationJobHandler(new Factory(db), events, bank, new EmailConfiguration(),
                protection, NullLogger<RefTestExpirationJobHandler>.Instance, NullLogger<JobEnqueueService>.Instance,
                CompleteRefTestHandlerTests.Rules, clock, jobs: new BackgroundJobConfiguration { LockDurationMinutes = 1 });
            await using var services = new ServiceCollection().AddSingleton<TimeProvider>(clock)
                .AddKeyedSingleton<IJobHandler>(JobType.RefTestExpiration, handler).BuildServiceProvider();
            await BackgroundJobService.ProcessJobAsync(owner, services, queue, NullLogger.Instance, 3, ct);
        }

        Assert.Equal(1, calls);
        Assert.Equal(0, recorder.Count);
        var job = await b.Jobs.AsNoTracking().SingleAsync(ct);
        Assert.Equal(lost ? JobStatus.Processing : JobStatus.Failed, job.Status);
        Assert.Equal((api ? 0 : 1) + (lost ? 0 : 1), job.Attempts);
        if (!lost) Assert.Equal(new ScoringRedirectException().Message, job.ErrorMessage);
        var frozen = await b.RefTests.AsNoTracking().SingleAsync(ct);
        Assert.Equal(job.Id, frozen.PendingSubmissionId);
        Assert.Equal(["a1"], frozen.SelectedAnswerIds);
    }

    [Theory]
    [InlineData("lost-reply")]
    [InlineData("cancelled")]
    [InlineData("exhausted")]
    public async Task RenewalDoesNotTransferOwnershipToAStaleWriter(string scenario)
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var a = db.CreateContext();
        await using var b = db.CreateContext();
        var title = RefTestTitle.Create("Timing");
        var start = DateTime.UtcNow.AddMinutes(-2);
        var clock = new Clock(start.AddMinutes(1));
        var test = RefTest.Create(title.Id, "Test", "Fixture", "test@example.invalid", 2, 30,
            ["q1", "q2"], false, true, now: start);
        test.AcceptPrivacyNotice("v1", start);
        test.Start("v1", start);
        a.AddRange(title, test);
        await a.SaveChangesAsync(ct);
        var lease = TimeSpan.FromMinutes(1);
        var original = await SubmissionStore.ReserveAsync(a, test, ["a1"], "en", clock, lease, ct);
        var owner = await b.Jobs.AsNoTracking().SingleAsync(ct);
        clock.Now = original.LockedUntil!.Value.AddSeconds(-34);
        var settings = new BackgroundJobConfiguration { LockDurationMinutes = 1 };
        var current = new ExpirationCommit(b, owner, clock, settings);
        var stale = new ExpirationCommit(a, original, clock, settings);
        if (scenario == "cancelled")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                current.VerifyScoreAsync(test.Id, test.Version, true, new CancellationToken(true)));
            Assert.Equal(original.Version, await a.Jobs.Select(j => j.Version).SingleAsync(ct));
            return;
        }
        await current.VerifyScoreAsync(test.Id, test.Version, true, ct);
        // Replay the old snapshot as if the conditional update reply was lost.
        await Assert.ThrowsAsync<ExpirationClaimLostException>(() =>
            stale.VerifyScoreAsync(test.Id, test.Version, true, ct));
        var queue = new EfJobQueueStore(a, NullLogger<EfJobQueueStore>.Instance);
        Assert.Empty(await queue.FailExpiredFinalAttemptJobsAsync(original.LockedUntil.Value, 1, 10, ct));
        var key = original.ActiveExpirationKey;
        original.MarkAsFailed("stale", 1, clock.Now);
        Assert.False(await queue.SaveExpirationFailureAsync(original, key, clock.Now, ct));
        if (scenario == "exhausted")
        {
            key = owner.ActiveExpirationKey;
            owner.MarkAsFailed("bank unavailable", 1, clock.Now);
            Assert.True(await queue.SaveExpirationFailureAsync(owner, key, clock.Now, ct));
        }
        else
        {
            // A crash after renewal still consumes the original attempt at expiry.
            Assert.Single(await queue.FailExpiredFinalAttemptJobsAsync(owner.LockedUntil!.Value, 1, 10, ct));
        }
        var failed = await a.Jobs.AsNoTracking().SingleAsync(ct);
        Assert.Equal(JobStatus.Failed, failed.Status);
        Assert.Equal(1, failed.Attempts);
        Assert.Equal(failed.Id, await a.RefTests.Select(t => t.PendingSubmissionId).SingleAsync(ct));
    }

    [Theory]
    [InlineData(1, 24000, false)]
    [InlineData(1, 24999, false)]
    [InlineData(1, 25000, true)]
    [InlineData(1, 25001, true)]
    [InlineData(1, 26000, true)]
    [InlineData(5, 24000, false)]
    [InlineData(5, 25000, false)]
    [InlineData(5, 26000, false)]
    [InlineData(10, 565000, true)]
    public async Task HealthyRecoveryPreservesAttemptBudget(int minutes, int lookupMs, bool renew)
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var a = db.CreateContext();
        await using var b = db.CreateContext();
        var title = RefTestTitle.Create("Timing");
        var start = DateTime.UtcNow.AddMinutes(-2);
        var clock = new Clock(start.AddMinutes(1));
        var test = RefTest.Create(title.Id, "Test", "Fixture", "test@example.invalid", 2, 30,
            ["q1", "q2"], false, true, now: start);
        test.AcceptPrivacyNotice("v1", start);
        test.Start("v1", start);
        a.AddRange(title, test);
        await a.SaveChangesAsync(ct);
        var interrupted = await SubmissionStore.ReserveAsync(a, test, ["a1"], "en", clock,
            TimeSpan.FromSeconds(1), ct);
        var queue = new EfJobQueueStore(b, NullLogger<EfJobQueueStore>.Instance);
        var lease = TimeSpan.FromMinutes(minutes);
        var owner = await queue.ClaimJobAsync(interrupted.Id, 3, lease, ct);
        Assert.NotNull(owner);
        queue.DetachClaim(owner);
        var initial = owner.Version;
        var until = owner.LockedUntil!.Value;
        clock.Now = until - lease;
        var (events, recorder) = CompleteRefTestHandlerTests.Recorder.Create();
        var calls = 0;
        var bank = new CompleteRefTestHandlerTests.FakeScoring(async () =>
        {
            calls++;
            var current = await a.Jobs.AsNoTracking().SingleAsync(ct);
            Assert.Equal(1, current.Attempts);
            Assert.Equal(initial + (renew ? 1 : 0), current.Version);
            Assert.Equal(renew ? clock.Now + lease : until, current.LockedUntil);
            Assert.Equal(owner.Version, current.Version);
            Assert.Equal(owner.LockedUntil, current.LockedUntil);
            Assert.True(current.LockedUntil > clock.Now.AddSeconds(35));
        })
        {
            DuringRead = () =>
            {
                clock.Now = clock.Now.AddMilliseconds(lookupMs);
                return Task.CompletedTask;
            }
        };
        var handler = new RefTestExpirationJobHandler(new Factory(db), events, bank, new EmailConfiguration(),
            new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider()),
            NullLogger<RefTestExpirationJobHandler>.Instance, NullLogger<JobEnqueueService>.Instance,
            CompleteRefTestHandlerTests.Rules, clock,
            jobs: new BackgroundJobConfiguration { LockDurationMinutes = minutes });
        Assert.Equal(ExpirationOutcome.Committed, await handler.ProcessClaimAsync(owner, ct));
        Assert.Equal(1, calls);
        Assert.Equal(1, recorder.Count);
        Assert.Single(await a.Jobs.Where(j => j.JobType == JobType.ResultEmail).ToListAsync(ct));
        Assert.Null((await a.RefTests.AsNoTracking().SingleAsync(ct)).PendingSubmissionId);
    }

    [Theory]
    [InlineData("recover")]
    [InlineData("reset")]
    [InlineData("withdraw")]
    [InlineData("exhausted")]
    public async Task InterruptedSubmissionStaysFrozenUntilRecoveryOrInvalidation(string scenario)
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var a = db.CreateContext();
        await using var b = db.CreateContext();
        var title = RefTestTitle.Create("Timing");
        var start = DateTime.UtcNow.AddMinutes(-2);
        var clock = new Clock(start.AddMinutes(1));
        var test = RefTest.Create(title.Id, "Test", "Fixture", "test@example.invalid", 2, 30,
            ["q1", "q2"], false, true, now: start);
        var token = test.GetIssuedToken();
        test.AcceptPrivacyNotice("1.0", start);
        test.Start("1.0", start);
        a.AddRange(title, test);
        await a.SaveChangesAsync(ct);
        var stale = await b.RefTests.SingleAsync(ct);
        var claim = await SubmissionStore.ReserveAsync(a, test, ["a1"], "en", clock, TimeSpan.FromSeconds(1), ct);
        await Assert.ThrowsAnyAsync<DbUpdateException>(() =>
            SubmissionStore.ReserveAsync(b, stale, ["b1"], "en", clock, TimeSpan.FromSeconds(1), ct));
        b.ChangeTracker.Clear();
        var frozen = await b.RefTests.SingleAsync(ct);
        Assert.Equal(claim.Id, frozen.PendingSubmissionId);
        Assert.Equal(["a1"], frozen.SelectedAnswerIds);
        Assert.Throws<InvalidRefTestStatusException>(() => frozen.ExtendTime(1));
        Assert.Throws<InvalidRefTestStatusException>(() => frozen.SaveProgress(0, [], "en"));
        var protection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        var queue = new EfJobQueueStore(b, NullLogger<EfJobQueueStore>.Instance);
        if (scenario == "exhausted")
        {
            Assert.Single(await queue.FailExpiredFinalAttemptJobsAsync(DateTime.UtcNow, 1, 10, ct));
            var sessions = new RefTestSessionTokenService(new EphemeralDataProtectionProvider(), clock);
            var view = await RefTestQueries.GetRefTestByTokenAsync(token, a, new RefTestExpirationConfiguration(),
                sessions, new JobEnqueueService(a, protection, NullLogger<JobEnqueueService>.Instance), ct, clock);
            Assert.True(view!.SubmissionFailed);
            Assert.False(view.SubmissionPending);
            Assert.False(frozen.IsExpired(TimeSpan.FromDays(7), start.AddDays(1)));
            Assert.Equal(0, await queue.DeleteOldJobsAsync(DateTime.UtcNow.AddDays(1), DateTime.UtcNow.AddDays(1), ct));
            var failed = await b.Jobs.AsNoTracking().SingleAsync(ct);
            Assert.True(await SubmissionStore.RecoverFailedAsync(a, failed.Id, failed.Version, ct));
            Assert.False(await SubmissionStore.RecoverFailedAsync(a, failed.Id, failed.Version, ct));
            scenario = "recover";
        }

        var recovered = await queue.ClaimJobAsync(claim.Id, 3, TimeSpan.FromMinutes(1), ct);
        Assert.NotNull(recovered);
        var (events, recorder) = CompleteRefTestHandlerTests.Recorder.Create();
        var bank = new CompleteRefTestHandlerTests.FakeScoring(async () =>
        {
            if (scenario == "recover") return;
            if (scenario == "reset") frozen.SoftReset();
            else frozen.Anonymize();
            await b.SaveChangesAsync(ct);
        });
        var handler = new RefTestExpirationJobHandler(new Factory(db), events, bank, new EmailConfiguration(),
            protection, NullLogger<RefTestExpirationJobHandler>.Instance, NullLogger<JobEnqueueService>.Instance,
            CompleteRefTestHandlerTests.Rules);
        await handler.HandleAsync(recovered, ct);
        var final = await a.RefTests.AsNoTracking().SingleAsync(ct);
        Assert.Null(final.PendingSubmissionId);
        Assert.Null(final.SubmittedAt);
        Assert.Equal(scenario == "recover", final.Status == RefTestStatus.Completed);
        Assert.Equal(scenario == "recover" ? 1 : 0, recorder.Count);
        Assert.Equal(recorder.Count, await a.Jobs.CountAsync(j => j.JobType == JobType.ResultEmail, ct));
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(-1, false)]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    public async Task ValidatedSubmissionWinsBeforeCutoffEvenWhenScoringFinishesLater(int offset, bool automatic)
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var a = db.CreateContext();
        await using var b = db.CreateContext();
        var title = RefTestTitle.Create("Timing");
        var start = DateTime.UtcNow.AddMinutes(-46);
        var cutoff = start.AddMinutes(46);
        var clock = new Clock(cutoff.AddMilliseconds(offset));
        var test = RefTest.Create(title.Id, "Test", "Fixture", "test@example.invalid", 2, 30,
            ["q1", "q2"], false, automatic, now: start);
        test.AcceptPrivacyNotice("1.0", start);
        test.Start("1.0", start);
        test.ExtendTime(15);
        test.SaveProgress(0, [], "en", start);
        var token = test.GetIssuedToken();
        a.AddRange(title, test);
        await a.SaveChangesAsync(ct);
        var protection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        var sessions = new RefTestSessionTokenService(new EphemeralDataProtectionProvider(), clock);
        JobEnqueueService Queue(RefTestManagementContext context) =>
            new(context, protection, NullLogger<JobEnqueueService>.Instance, clock);
        var (events, recorder) = CompleteRefTestHandlerTests.Recorder.Create();
        var calls = 0;
        var bank = new CompleteRefTestHandlerTests.FakeScoring(async () =>
        {
            calls++;
            clock.Now = cutoff.AddMinutes(1);
            Assert.False(await b.RefTests.Where(RefTestExpirationQueries.IsDueForExpiration(
                clock.Now, TimeSpan.FromDays(7))).AnyAsync(ct));
            var pending = await RefTestQueries.GetRefTestByTokenAsync(token, b,
                new RefTestExpirationConfiguration(), sessions, Queue(b), ct, clock);
            Assert.True(pending!.SubmissionPending);
            await Assert.ThrowsAsync<InvalidRefTestStatusException>(() =>
                RefTestLifecycleMutations.CompleteRefTestAsync(new(token, ["a1"], "en"), b,
                    new CompleteRefTestHandlerTests.FakeScoring(() => throw new InvalidOperationException("Replayed score")),
                    Queue(b), new EmailConfiguration(), CompleteRefTestHandlerTests.Rules, events, sessions, ct, clock));
            Assert.Equal(["a1"], pending.SelectedAnswerIds);
            var held = await b.Jobs.AsNoTracking().SingleAsync(ct);
            Assert.Equal(JobStatus.Processing, held.Status);
            Assert.DoesNotContain("a1", held.Payload.Split('"'));
        });
        Task Submit() => RefTestLifecycleMutations.CompleteRefTestAsync(new(token, ["a1"], "en"), a, bank,
            Queue(a), new EmailConfiguration(), CompleteRefTestHandlerTests.Rules, events, sessions, ct, clock);
        if (offset >= 0)
        {
            await Assert.ThrowsAsync<InvalidRefTestStatusException>(Submit);
            Assert.Equal(0, calls);
            Assert.Empty(await b.Jobs.ToListAsync(ct));
            Assert.Empty((await b.RefTests.SingleAsync(ct)).SelectedAnswerIds);
            return;
        }

        await Submit();
        await Submit();
        await Assert.ThrowsAsync<RefTestValidationException>(() =>
            RefTestLifecycleMutations.CompleteRefTestAsync(new(token, ["b1"], "en"), b, bank,
                Queue(b), new EmailConfiguration(), CompleteRefTestHandlerTests.Rules, events, sessions, ct, clock));
        var result = await b.RefTests.AsNoTracking().SingleAsync(ct);
        Assert.Equal(RefTestStatus.Completed, result.Status);
        Assert.Equal(["a1"], result.SelectedAnswerIds);
        Assert.Equal(1, calls);
        Assert.Equal(1, recorder.Count);
        Assert.Equal(automatic ? 1 : 0, await b.Jobs.CountAsync(j => j.JobType == JobType.ResultEmail, ct));
    }
}
