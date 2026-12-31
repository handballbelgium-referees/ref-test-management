using System.Reflection;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Hosting.BackgroundServices;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionFixture;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class RefTestExpirationJobHandlerTests
{
    private static readonly DateTime Opening = new(2035, 1, 1, 12, 0, 0, DateTimeKind.Utc);
    private readonly List<(string Method, DateTime At)> _events = [];
    private readonly RefTestInvitationTokenProtection _protection = new(new EphemeralDataProtectionProvider());

    [Fact]
    public async Task Sweep_claim_and_expiration_share_the_clock_and_legacy_validity_from_opening()
    {
        var config = new RefTestExpirationConfiguration { ExpirationIfNotStarted = TimeSpan.FromDays(1) };
        var cutoff = Opening.Add(config.ExpirationIfNotStarted);
        using var fixture = new ExamSessionFixture { Now = cutoff.AddSeconds(-1) };
        await using var db = fixture.CreateDbContext();
        await SeedAsync(db, legacy: true);
        await using var provider = new ServiceCollection()
            .AddSingleton<IDbContextFactory<RefTestManagementContext>>(fixture)
            .AddSingleton<IJobEnqueueService>(new JobEnqueueService(db, _protection,
                NullLogger<JobEnqueueService>.Instance, fixture))
            .BuildServiceProvider();
        using var sweep = new Sweep(provider, config, fixture);
        await sweep.RunAsync(Cancellation);
        Assert.False(await db.Jobs.AnyAsync(Cancellation));

        fixture.Now = cutoff;
        await sweep.RunAsync(Cancellation);
        var job = await db.Jobs.SingleAsync(Cancellation);
        Assert.Equal(cutoff, job.ExecuteAfter);
        var queue = new EfJobQueueStore(db, NullLogger<EfJobQueueStore>.Instance, fixture);
        var lease = TimeSpan.FromMinutes(2);
        fixture.Now = cutoff.AddSeconds(-1);
        Assert.Null(await queue.ClaimJobAsync(job.Id, 3, lease, Cancellation));
        fixture.Now = cutoff;
        var claimed = await queue.ClaimJobAsync(job.Id, 3, lease, Cancellation);
        Assert.NotNull(claimed);
        Assert.Equal(cutoff.Add(lease), claimed.LockedUntil);

        var handler = Handler(fixture, config);
        await handler.HandleAsync(claimed, Cancellation);
        await handler.HandleAsync(claimed, Cancellation);
        var expired = await db.RefTests.AsNoTracking().SingleAsync(Cancellation);
        Assert.Equal(RefTestStatus.Expired, expired.Status);
        Assert.Equal(cutoff, expired.ExpiredAt);
        Assert.Equal((nameof(IRefTestSubscriptionService.PublishRefTestExpiredAsync), cutoff), Assert.Single(_events));
    }

    [Fact]
    public async Task Reschedule_after_selection_moves_expiration_to_the_new_exclusive_deadline()
    {
        using var fixture = new ExamSessionFixture { Now = Opening.AddMinutes(2) };
        await using var db = fixture.CreateDbContext();
        var attempt = await SeedAsync(db);
        var job = ExpirationJob(attempt, RefTestExpirationAction.MarkAsExpired);
        var cutoff = Opening.AddMinutes(20);
        attempt.ReplaceSchedule(new RefTestSchedule(InvitationMode.Disabled, null, Opening, cutoff, "UTC"));
        await db.SaveChangesAsync(Cancellation);

        var handler = Handler(fixture);
        await handler.HandleAsync(job, Cancellation);
        Assert.Equal(RefTestStatus.Pending, (await db.RefTests.AsNoTracking().SingleAsync(Cancellation)).Status);
        Assert.Empty(_events);
        fixture.Now = cutoff;
        await handler.HandleAsync(job, Cancellation);
        Assert.Equal(cutoff, (await db.RefTests.AsNoTracking().SingleAsync(Cancellation)).ExpiredAt);
        Assert.Single(_events);
    }

    [Fact]
    public async Task Cancelled_job_and_withdrawn_attempt_are_ignored()
    {
        using var fixture = new ExamSessionFixture { Now = Opening.AddMinutes(2) };
        await using var db = fixture.CreateDbContext();
        var attempt = await SeedAsync(db);
        var cancelled = ExpirationJob(attempt, RefTestExpirationAction.MarkAsExpired);
        cancelled.Cancel("Cancelled", fixture.Now.UtcDateTime);
        var handler = Handler(fixture);
        await handler.HandleAsync(cancelled, Cancellation);

        var job = ExpirationJob(attempt, RefTestExpirationAction.MarkAsExpired);
        attempt.Anonymize(fixture.Now.UtcDateTime);
        await db.SaveChangesAsync(Cancellation);
        await handler.HandleAsync(job, Cancellation);
        Assert.Null((await db.RefTests.AsNoTracking().SingleAsync(Cancellation)).ExpiredAt);
        Assert.Empty(_events);
    }

    [Fact]
    public async Task Extension_winning_during_timeout_discards_the_losing_grade_and_delivery()
    {
        var due = Opening.AddMinutes(30).Add(RefTestExpirationRules.DeadlineGrace);
        using var fixture = new ExamSessionFixture { Now = due };
        await using var db = fixture.CreateDbContext();
        var attempt = await SeedAsync(db);
        attempt.AcceptPrivacyNotice("v1", Opening);
        attempt.Start("v1", Opening);
        await db.SaveChangesAsync(Cancellation);
        fixture.BeforeSave = async () =>
        {
            await using var winner = fixture.CreateDbContext();
            (await winner.RefTests.SingleAsync(Cancellation)).ExtendTime(10);
            await winner.SaveChangesAsync(Cancellation);
        };

        await Handler(fixture).HandleAsync(ExpirationJob(attempt, RefTestExpirationAction.AutoComplete), Cancellation);
        Assert.Null(fixture.BeforeSave);
        var saved = await db.RefTests.AsNoTracking().SingleAsync(Cancellation);
        Assert.Equal(RefTestStatus.InProgress, saved.Status);
        Assert.Equal(40, saved.MaxTimeInMinutes);
        Assert.Null(saved.CompletionId);
        Assert.Null(saved.ScorePublishedAtUtc);
        Assert.False(await db.ResultDeliveryIntents.AnyAsync(Cancellation));
        Assert.False(await db.AuditEvents.AnyAsync(e => e.Type == "RefTestCompleted", Cancellation));
        Assert.Empty(_events);
    }

    [Fact]
    public async Task Queued_auto_completion_waits_for_the_extended_timer_and_grace_then_scores_once()
    {
        var due = Opening.AddMinutes(30).Add(RefTestExpirationRules.DeadlineGrace);
        using var fixture = new ExamSessionFixture { Now = due };
        await using var db = fixture.CreateDbContext();
        var attempt = await SeedAsync(db);
        attempt.AcceptPrivacyNotice("v1", Opening);
        attempt.Start("v1", Opening);
        await db.SaveChangesAsync(Cancellation);
        var job = ExpirationJob(attempt, RefTestExpirationAction.AutoComplete);
        attempt.ExtendTime(10);
        await db.SaveChangesAsync(Cancellation);

        var handler = Handler(fixture);
        await handler.HandleAsync(job, Cancellation);
        var extended = due.AddMinutes(10);
        fixture.Now = extended.AddSeconds(-1);
        await handler.HandleAsync(job, Cancellation);
        Assert.Equal(RefTestStatus.InProgress, (await db.RefTests.AsNoTracking().SingleAsync(Cancellation)).Status);
        Assert.False(await db.Jobs.AnyAsync(Cancellation));
        Assert.Empty(_events);

        fixture.Now = extended;
        await handler.HandleAsync(job, Cancellation);
        await handler.HandleAsync(job, Cancellation);
        var completed = await db.RefTests.AsNoTracking().SingleAsync(Cancellation);
        Assert.Equal(extended, completed.CompletedAt);
        Assert.Equal(extended, completed.ScorePublishedAtUtc);
        Assert.Null(completed.ReviewPublishedAtUtc);
        var intent = await db.ResultDeliveryIntents.SingleAsync(Cancellation);
        Assert.Equal(completed.PublicationKey, intent.CompletionKey);
        Assert.Equal(PublicationContent.Score, intent.Content);
        Assert.Equal(ResultDeliveryStatus.Queued, intent.Status);
        Assert.Equal((nameof(IRefTestSubscriptionService.PublishRefTestCompletedAsync), extended), Assert.Single(_events));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Outage_at_expiry_commits_the_grade_and_planning_job_together_or_retries(bool failWrite)
    {
        var due = Opening.AddMinutes(30).Add(RefTestExpirationRules.DeadlineGrace);
        using var fixture = new ExamSessionFixture { Now = due };
        await using var db = fixture.CreateDbContext();
        var attempt = await SeedAsync(db);
        attempt.AcceptPrivacyNotice("v1", Opening);
        attempt.Start("v1", Opening);
        attempt.SaveProgress(0, ["selected"], "en", Opening);
        await db.SaveChangesAsync(Cancellation);
        var job = ExpirationJob(attempt, RefTestExpirationAction.AutoComplete);
        var unavailable = new CreationSettings(null);
        var handler = Handler(fixture, settings: unavailable);
        if (failWrite)
        {
            fixture.BeforeSave = () => throw new InvalidOperationException("Injected write failure.");
            await Assert.ThrowsAsync<InvalidOperationException>(() => handler.HandleAsync(job, Cancellation));
            Assert.Null(fixture.BeforeSave);
            Assert.Empty(_events);
            var unchanged = await db.RefTests.AsNoTracking().SingleAsync(Cancellation);
            Assert.Equal(RefTestStatus.InProgress, unchanged.Status);
            Assert.Null(unchanged.CompletionId);
            Assert.Null(unchanged.ScorePublishedAtUtc);
            Assert.False(await db.Jobs.AnyAsync(Cancellation));
            Assert.False(await db.ResultDeliveryIntents.AnyAsync(Cancellation));
        }

        await handler.HandleAsync(job, Cancellation);
        await handler.HandleAsync(job, Cancellation);
        var saved = await db.RefTests.AsNoTracking().SingleAsync(Cancellation);
        Assert.Equal(RefTestStatus.Completed, saved.Status);
        Assert.Equal("selected", Assert.Single(saved.SelectedAnswerIds));
        Assert.True(saved.Passed);
        Assert.Equal(due, saved.CompletedAt);
        Assert.Equal(due, saved.ScorePublishedAtUtc);
        Assert.Null(saved.ReviewPublishedAtUtc);
        Assert.False(await db.ResultDeliveryIntents.AnyAsync(Cancellation));
        SettingsDeliveryTests.AssertPlanningJob(await db.Jobs.SingleAsync(Cancellation), saved, PublicationContent.Score);
        Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.Type == "RefTestCompleted", Cancellation));
        Assert.Equal((nameof(IRefTestSubscriptionService.PublishRefTestCompletedAsync), due), Assert.Single(_events));
    }

    private static async Task<RefTest> SeedAsync(RefTestManagementContext db, bool legacy = false)
    {
        var title = RefTestTitle.Create("Fixture");
        var attempt = RefTest.Create(title.Id, Participant.FirstName, Participant.LastName, Participant.Email,
            1, 30, ["q"], false, true, scheduledAt: legacy ? Opening : null, now: Opening.AddDays(-10),
            schedule: legacy ? null : new RefTestSchedule(InvitationMode.Disabled, null, Opening, Opening.AddMinutes(2), "UTC"),
            scoringPolicy: new ScoringPolicy(new(80, 1, -1, 0, false, false), ScoringOrigin.Deployment, Opening.AddDays(-10), 1));
        attempt.FreezePublication(RefTestPublicationDefaults.Freeze(false, Opening.AddDays(-10)));
        db.AddRange(title, attempt);
        await db.SaveChangesAsync(Cancellation);
        return attempt;
    }

    private static Job ExpirationJob(RefTest attempt, RefTestExpirationAction action) =>
        Job.Create(JobType.RefTestExpiration, JsonSerializer.Serialize(new RefTestExpirationPayload(attempt.Id, action)),
            now: Opening, refTestId: attempt.Id);

    private RefTestExpirationJobHandler Handler(ExamSessionFixture fixture, RefTestExpirationConfiguration? config = null,
        ISettingsReader? settings = null)
    {
        var subscriptions = DispatchProxy.Create<IRefTestSubscriptionService, ServiceProxy>();
        ((ServiceProxy)(object)subscriptions).Call = (method, args) =>
        {
            _events.Add((method, (DateTime)args[2]!));
            return Task.CompletedTask;
        };
        var questions = DispatchProxy.Create<IIhfRulesQuestionsService, ServiceProxy>();
        ((ServiceProxy)(object)questions).Call = (method, _) =>
        {
            Assert.Equal(nameof(IIhfRulesQuestionsService.CalculateScoreAsync), method);
            return Task.FromResult(new ScoreCalculation(1, 1, 1, 1, 100, [], []));
        };
        return new RefTestExpirationJobHandler(fixture, subscriptions, questions, new EmailConfiguration(), _protection,
            NullLogger<RefTestExpirationJobHandler>.Instance, NullLogger<JobEnqueueService>.Instance, fixture, config,
            settings: settings);
    }

    private sealed class Sweep(IServiceProvider provider, RefTestExpirationConfiguration config, TimeProvider clock)
        : RefTestExpirationService(provider, NullLogger<RefTestExpirationService>.Instance, config, clock)
    {
        public Task RunAsync(CancellationToken cancellationToken) => RunOnceAsync(cancellationToken);
    }
}
