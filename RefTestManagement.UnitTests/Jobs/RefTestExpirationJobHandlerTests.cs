using System.Text.Json;
using Handball.Belgium.RefTestManagement.Api.Graphql.Queries;
using Handball.Belgium.RefTestManagement.Hosting.BackgroundServices;
using Microsoft.Extensions.DependencyInjection;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class RefTestExpirationJobHandlerTests
{
    private static async Task<Job> Claim(RefTestManagementContext db, RefTest test, CancellationToken ct)
    {
        var payload = new RefTestExpirationPayload(test.Id, RefTestExpirationAction.AutoComplete, test.Version);
        var job = Job.CreateExpiration(test.Id, test.Version, (int)payload.Action, JsonSerializer.Serialize(payload));
        job.MarkAsProcessing(TimeSpan.FromHours(2));
        db.Add(job);
        await db.SaveChangesAsync(ct);
        db.Entry(job).State = EntityState.Detached;
        return job;
    }

    private sealed class Factory(SqliteTestDatabase db) : IDbContextFactory<RefTestManagementContext>
    {
        public RefTestManagementContext CreateDbContext() => db.CreateContext();
    }

    private sealed class Clock(DateTime start) : TimeProvider
    {
        public int Minutes { get; set; } = 32;
        public override DateTimeOffset GetUtcNow() => start.AddMinutes(Minutes);
    }

    private sealed class Sweep(IServiceProvider services, TimeProvider clock)
        : RefTestExpirationService(services, NullLogger<RefTestExpirationService>.Instance, timeProvider: clock)
    {
        public Task RunAsync(CancellationToken ct) => RunOnceAsync(ct);
    }

    [Fact]
    public async Task ExpiringUnopenedTestCommitsClaimEvenIfPublicationFails()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var a = db.CreateContext();
        var title = RefTestTitle.Create("Timing");
        var test = RefTest.Create(title.Id, "Test", "Fixture", "test@example.invalid", 2, 30,
            ["q1", "q2"], false, false, now: DateTime.UtcNow.AddYears(-1));
        var payload = new RefTestExpirationPayload(test.Id, RefTestExpirationAction.MarkAsExpired, test.Version);
        var job = Job.CreateExpiration(test.Id, test.Version, (int)payload.Action, JsonSerializer.Serialize(payload));
        job.MarkAsProcessing(TimeSpan.FromMinutes(1));
        a.AddRange(title, test, job);
        await a.SaveChangesAsync(ct);
        // This recorder throws for every publication except completion.
        var (events, _) = CompleteRefTestHandlerTests.Recorder.Create();
        var handler = new RefTestExpirationJobHandler(new Factory(db), events,
            new CompleteRefTestHandlerTests.FakeScoring(), new EmailConfiguration(),
            new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider()),
            NullLogger<RefTestExpirationJobHandler>.Instance, NullLogger<JobEnqueueService>.Instance,
            CompleteRefTestHandlerTests.Rules);
        Assert.Equal(ExpirationOutcome.Committed, await handler.ProcessClaimAsync(job, ct));
        Assert.Equal(ExpirationOutcome.LostClaim, await handler.ProcessClaimAsync(job, ct));
        Assert.Equal(RefTestStatus.Expired, await a.RefTests.Select(t => t.Status).SingleAsync(ct));
        Assert.Equal(JobStatus.Completed, await a.Jobs.Select(j => j.Status).SingleAsync(ct));
    }

    [Theory]
    [InlineData("short")]
    [InlineData("read")]
    [InlineData("score")]
    [InlineData("replacement-held")]
    [InlineData("replacement-first")]
    public async Task OnlyCurrentLeaseCanFinalizeThroughWorker(string scenario)
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var a = db.CreateContext();
        await using var b = db.CreateContext();
        var title = RefTestTitle.Create("Timing");
        var start = DateTime.UtcNow.AddMinutes(-32);
        var test = RefTest.Create(title.Id, "Test", "Fixture", "test@example.invalid", 2, 30,
            ["q1", "q2"], false, true, now: start);
        test.AcceptPrivacyNotice("v1", start);
        test.Start("v1", start);
        a.AddRange(title, test);
        await a.SaveChangesAsync(ct);
        var protection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        var logger = NullLogger<JobEnqueueService>.Instance;
        var producer = new JobEnqueueService(a, protection, logger);
        await producer.EnqueueRefTestExpirationAsync(
            new RefTestExpirationPayload(test.Id, RefTestExpirationAction.AutoComplete, test.Version), cancellationToken: ct);
        var id = await a.Jobs.Select(j => j.Id).SingleAsync(ct);
        var owner = new EfJobQueueStore(a, NullLogger<EfJobQueueStore>.Instance);
        var other = new EfJobQueueStore(b, NullLogger<EfJobQueueStore>.Instance);
        var lease = TimeSpan.FromMinutes(1);
        var first = await owner.ClaimJobAsync(id, 3, lease, ct);
        Assert.NotNull(first);
        var (events, recorder) = CompleteRefTestHandlerTests.Recorder.Create();
        var calls = 0;
        Job? replacement = null;
        IServiceProvider? services = null;
        Task Process(Job job, EfJobQueueStore queue) =>
            BackgroundJobService.ProcessJobAsync(job, services!, queue, NullLogger.Instance, 3, ct);
        Task LoseLease() => b.Jobs.Where(j => j.Id == id).ExecuteUpdateAsync(
            update => update.SetProperty(j => j.LockedUntil, DateTime.UtcNow.AddSeconds(-1)), ct);
        var bank = new CompleteRefTestHandlerTests.FakeScoring(async () =>
        {
            if (++calls != 1 || scenario is "read" or "short") return;
            await LoseLease();
            if (scenario == "score") return;
            replacement = await other.ClaimJobAsync(id, 3, lease, ct);
            if (scenario == "replacement-first") await Process(replacement!, other);
        });
        if (scenario == "read") bank.DuringRead = LoseLease;
        if (scenario == "short")
            bank.DuringRead = () => b.Jobs.Where(j => j.Id == id).ExecuteUpdateAsync(
                update => update.SetProperty(j => j.LockedUntil, DateTime.UtcNow.AddSeconds(5)), ct);
        var handler = new RefTestExpirationJobHandler(new Factory(db), events, bank, new EmailConfiguration(),
            protection, NullLogger<RefTestExpirationJobHandler>.Instance, logger, CompleteRefTestHandlerTests.Rules);
        await using var container = new ServiceCollection()
            .AddKeyedSingleton<IJobHandler>(JobType.RefTestExpiration, handler).BuildServiceProvider();
        services = container;
        await Process(first, owner);
        await using var check = db.CreateContext();
        if (scenario != "replacement-first")
        {
            Assert.Equal(0, recorder.Count);
            Assert.Equal(RefTestStatus.InProgress, await check.RefTests.Select(t => t.Status).SingleAsync(ct));
            var held = await check.Jobs.AsNoTracking().SingleAsync(ct);
            Assert.Equal(JobStatus.Processing, held.Status);
            Assert.NotNull(held.ActiveExpirationKey);
            Assert.Equal(scenario is "read" or "short" ? 0 : 1, calls);
            if (scenario == "short") await LoseLease();
            bank.DuringRead = null;
            replacement ??= await other.ClaimJobAsync(id, 3, lease, ct);
            Assert.NotNull(replacement);
            await Process(replacement, other);
        }
        Assert.Equal(1, recorder.Count);
        Assert.Equal(scenario is "read" or "short" ? 1 : 2, calls);
        Assert.Equal(1, await check.Jobs.CountAsync(j => j.JobType == JobType.ResultEmail, ct));
        var finished = await check.Jobs.SingleAsync(j => j.Id == id, ct);
        Assert.Equal(JobStatus.Completed, finished.Status);
        Assert.Equal(1, finished.Attempts);
        Assert.Null(finished.ActiveExpirationKey);
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task RepeatedExpiryWhileScoringMakesOneBankRequestAndOneResult(bool firstSweep, bool secondSweep)
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var producer = db.CreateContext();
        await using var competitor = db.CreateContext();
        var title = RefTestTitle.Create("Timing");
        // The minute-46 cutoff includes the full grace minute. SQLite date arithmetic
        // rounds fractional seconds, so align the test clock to a whole second.
        var start = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - 3600).UtcDateTime;
        var test = RefTest.Create(title.Id, "Test", "Fixture", "test@example.invalid", 2, 30,
            ["q1", "q2"], false, true, now: start);
        test.AcceptPrivacyNotice("v1", start);
        test.Start("v1", start);
        var token = test.GetIssuedToken();
        test.ExtendTime(15);
        producer.AddRange(title, test);
        await producer.SaveChangesAsync(ct);
        var clock = new Clock(start) { Minutes = 46 };
        var protection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        var sessions = new RefTestSessionTokenService(new EphemeralDataProtectionProvider(), clock);
        await using var services = new ServiceCollection()
            .AddSingleton<IDbContextFactory<RefTestManagementContext>>(new Factory(db))
            .AddScoped(sp => sp.GetRequiredService<IDbContextFactory<RefTestManagementContext>>().CreateDbContext())
            .AddScoped<IJobEnqueueService>(sp => new JobEnqueueService(sp.GetRequiredService<RefTestManagementContext>(),
                protection, NullLogger<JobEnqueueService>.Instance, clock))
            .BuildServiceProvider();
        using var sweep = new Sweep(services, clock);
        async Task Queue(bool useSweep)
        {
            if (useSweep)
            {
                await sweep.RunAsync(ct);
                return;
            }

            var enqueue = new JobEnqueueService(competitor, protection, NullLogger<JobEnqueueService>.Instance, clock);
            await Assert.ThrowsAsync<RefTestExpiredException>(() => RefTestQueries.GetRefTestByTokenAsync(
                token, competitor, new RefTestExpirationConfiguration(), sessions, enqueue, ct, clock));
        }
        clock.Minutes = 45;
        await sweep.RunAsync(ct);
        Assert.Empty(await producer.Jobs.ToListAsync(ct));
        clock.Minutes = 46;
        await Queue(firstSweep);
        var id = await producer.Jobs.Select(j => j.Id).SingleAsync(ct);
        var store = new EfJobQueueStore(producer, NullLogger<EfJobQueueStore>.Instance);
        var lease = TimeSpan.FromMinutes(1);
        var claimed = await store.ClaimJobAsync(id, 3, lease, ct);
        Assert.NotNull(claimed);

        var calls = 0;
        var (events, recorder) = CompleteRefTestHandlerTests.Recorder.Create();
        var bank = new CompleteRefTestHandlerTests.FakeScoring(async () =>
        {
            calls++;
            // The token lookup or sweep can run after a worker already started scoring.
            await Queue(secondSweep);
            var second = new EfJobQueueStore(competitor, NullLogger<EfJobQueueStore>.Instance);
            Assert.Empty(await second.GetReadyJobIdsAsync(DateTime.UtcNow, 3, 10, ct));
            Assert.Null(await second.ClaimJobAsync(id, 3, lease, ct));
        });
        var handler = new RefTestExpirationJobHandler(new Factory(db), events, bank, new EmailConfiguration(),
            protection, NullLogger<RefTestExpirationJobHandler>.Instance, NullLogger<JobEnqueueService>.Instance,
            CompleteRefTestHandlerTests.Rules, clock);
        // A re-claim increments the version. An old worker must stop before contacting the bank.
        await competitor.Jobs.Where(j => j.Id == id).ExecuteUpdateAsync(
            update => update.SetProperty(j => j.LockedUntil, DateTime.UtcNow.AddSeconds(-1)), ct);
        var next = new EfJobQueueStore(competitor, NullLogger<EfJobQueueStore>.Instance);
        var replacement = await next.ClaimJobAsync(id, 3, lease, ct);
        Assert.NotNull(replacement);
        await handler.HandleAsync(claimed, ct);
        Assert.Equal(0, calls);
        bank.DuringRead = async () =>
        {
            await competitor.Jobs.Where(j => j.Id == id).ExecuteUpdateAsync(
                update => update.SetProperty(j => j.LockedUntil, DateTime.UtcNow.AddSeconds(-1)), ct);
            await competitor.Entry(replacement).ReloadAsync(ct);
        };
        // Use the real current time for the lease check after the read.
        var late = new RefTestExpirationJobHandler(new Factory(db), events, bank, new EmailConfiguration(),
            protection, NullLogger<RefTestExpirationJobHandler>.Instance, NullLogger<JobEnqueueService>.Instance,
            CompleteRefTestHandlerTests.Rules);
        await late.HandleAsync(replacement, ct);
        Assert.Equal(0, calls);
        bank.DuringRead = null;
        var last = await store.ClaimJobAsync(id, 3, lease, ct);
        Assert.NotNull(last);
        await handler.HandleAsync(last, ct);
        await producer.Entry(test).ReloadAsync(ct);
        Assert.Equal(RefTestStatus.Completed, test.Status);
        Assert.Equal(1, calls);
        Assert.Equal(1, recorder.Count);
        Assert.Equal(1, await producer.Jobs.CountAsync(j => j.JobType == JobType.ResultEmail, ct));
        Assert.Equal(1, await producer.Jobs.CountAsync(j => j.JobType == JobType.RefTestExpiration, ct));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ExpirationRejectsAnIncompleteOrImpossibleScoreAndRetriesOnce(bool incomplete)
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var context = db.CreateContext();
        var start = DateTime.UtcNow;
        var title = RefTestTitle.Create("Fixture");
        var test = RefTest.Create(title.Id, "Test", "Fixture", "test@example.invalid", 2, 30,
            ["q1", "q2"], false, true, now: start);
        test.AcceptPrivacyNotice("v1", start);
        test.Start("v1", start);
        test.SaveProgress(1, ["a1"], "en", start);
        context.Add(title);
        context.Add(test);
        await context.SaveChangesAsync(ct);
        var bank = new CompleteRefTestHandlerTests.FakeScoring();
        var valid = bank.Score;
        if (incomplete) bank.Questions.RemoveAt(1);
        else bank.Score = valid with { AnswerScore = 99, Percentage = 150 };
        var (events, recorder) = CompleteRefTestHandlerTests.Recorder.Create();
        var handler = new RefTestExpirationJobHandler(new Factory(db), events, bank, new EmailConfiguration(),
            new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider()),
            NullLogger<RefTestExpirationJobHandler>.Instance, NullLogger<JobEnqueueService>.Instance,
            CompleteRefTestHandlerTests.Rules, new Clock(start));
        var job = await Claim(context, test, ct);
        await Assert.ThrowsAsync<RefTestValidationException>(() => handler.HandleAsync(job, ct));
        await context.Entry(test).ReloadAsync(ct);
        Assert.Equal(RefTestStatus.InProgress, test.Status);
        Assert.Equal(["a1"], test.SelectedAnswerIds);
        Assert.Null(test.CompletedAt);
        Assert.Empty(await context.Jobs.Where(j => j.JobType == JobType.ResultEmail).ToListAsync(ct));
        Assert.Equal(0, recorder.Count);

        if (incomplete) bank.Questions.Add(CompleteRefTestHandlerTests.FakeScoring.Item(2));
        bank.Score = valid;
        await handler.HandleAsync(job, ct);
        await handler.HandleAsync(job, ct);
        await context.Entry(test).ReloadAsync(ct);
        Assert.Equal(RefTestStatus.Completed, test.Status);
        Assert.Equal(50, test.Percentage);
        Assert.Equal(JobType.ResultEmail, (await context.Jobs.SingleAsync(j => j.JobType == JobType.ResultEmail, ct)).JobType);
        Assert.Equal(1, recorder.Count);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task ExpirationCannotOverrideExtensionOrIssueDuplicateResults(bool duringScoring, bool restart)
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var editor = db.CreateContext();
        var title = RefTestTitle.Create("Timing");
        editor.RefTestTitles.Add(title);
        var start = DateTime.UtcNow.Date.AddTicks(1234);
        var test = RefTest.Create(title.Id, "Test", "Fixture", "test@example.invalid", 2, 30,
            ["q1", "q2"], false, true, now: start);
        test.AcceptPrivacyNotice("v1", start);
        test.Start("v1", start);
        editor.RefTests.Add(test);
        await editor.SaveChangesAsync(ct);
        Job Due(long? version) => Job.Create(JobType.RefTestExpiration, JsonSerializer.Serialize(
            new RefTestExpirationPayload(test.Id, RefTestExpirationAction.AutoComplete, version)));

        var clock = new Clock(start);
        var (events, recorder) = CompleteRefTestHandlerTests.Recorder.Create();
        async Task Extend()
        {
            test.ExtendTime(15);
            await editor.SaveChangesAsync(ct);
        }

        var extended = false;
        async Task DuringScoring()
        {
            if (!duringScoring || extended) return;
            extended = true;
            await Extend();
        }

        var handler = new RefTestExpirationJobHandler(new Factory(db), events,
            new CompleteRefTestHandlerTests.FakeScoring(DuringScoring), new EmailConfiguration(),
            new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider()),
            NullLogger<RefTestExpirationJobHandler>.Instance, NullLogger<JobEnqueueService>.Instance,
            CompleteRefTestHandlerTests.Rules, clock);
        var original = await Claim(editor, test, ct);
        if (restart)
        {
            test.SoftReset();
            test.Start("v1", start.AddMinutes(32));
            await editor.SaveChangesAsync(ct);
            clock.Minutes = 64;
            await handler.HandleAsync(original, ct);
            await editor.Entry(test).ReloadAsync(ct);
            Assert.Equal(RefTestStatus.InProgress, test.Status);
            Assert.Empty(await editor.Jobs.Where(j => j.JobType == JobType.ResultEmail).ToListAsync(ct));
            Assert.Equal(0, recorder.Count);
            await handler.HandleAsync(await Claim(editor, test, ct), ct);
            Assert.Equal(1, recorder.Count);
            Assert.Equal(JobType.ResultEmail, (await editor.Jobs.SingleAsync(j => j.JobType == JobType.ResultEmail, ct)).JobType);
            return;
        }

        if (!duringScoring) await Extend();
        await handler.HandleAsync(original, ct);
        Assert.Equal(45, test.MaxTimeInMinutes);
        Assert.Equal(0, recorder.Count);
        await handler.HandleAsync(await Claim(editor, test, ct), ct);
        Assert.Empty(await editor.Jobs.Where(j => j.JobType == JobType.ResultEmail).ToListAsync(ct));

        clock.Minutes = 46;
        await handler.HandleAsync(original, ct);
        await handler.HandleAsync(Due(null), ct);
        await editor.Entry(test).ReloadAsync(ct);
        Assert.Equal(RefTestStatus.InProgress, test.Status);
        var current = await Claim(editor, test, ct);
        await handler.HandleAsync(current, ct);
        await handler.HandleAsync(current, ct);
        await editor.Entry(test).ReloadAsync(ct);
        Assert.Equal(RefTestStatus.Completed, test.Status);
        Assert.Equal(1, recorder.Count);
        Assert.Equal(JobType.ResultEmail, (await editor.Jobs.SingleAsync(j => j.JobType == JobType.ResultEmail, ct)).JobType);
    }
}
