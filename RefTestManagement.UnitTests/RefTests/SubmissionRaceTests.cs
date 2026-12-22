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
