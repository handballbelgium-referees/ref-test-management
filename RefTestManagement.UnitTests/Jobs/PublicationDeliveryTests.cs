using System.Collections.Immutable;
using System.Data;
using System.Reflection;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Hosting.BackgroundServices;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>Claim real SQLite jobs against independent worker contexts. No provider requests leave the test.</summary>
public sealed class PublicationDeliveryTests : TimeProvider, IDbContextFactory<RefTestManagementContext>, IDisposable
{
    private readonly SqliteTestDatabase _database = SqliteTestDatabase.Create();
    private DateTime _now = new(2031, 2, 1, 12, 0, 0, DateTimeKind.Utc);
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly List<PublicationContent> _handoffs = [];
    private int _questionReads;
    private int _refreshes;
    private Func<Task>? _beforeHandoff;
    private Func<Task>? _afterHandoff;
    private bool _failRefresh;
    private string? _bankFault;
    private DispatchCheck? _dispatch;
    private bool _pauseDispatch;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PauseBeforeOrDuringRenderingRetainsDueAndCoalescesOnResume(bool duringRender)
    {
        await using var db = CreateDbContext();
        var attempt = await CompleteAsync(db);
        var job = await ClaimAsync(db, await QueueAsync(db, attempt, PublicationContent.Score));
        var due = job.ExecuteAfter;
        _pauseDispatch = !duringRender;
        _beforeHandoff = () =>
        {
            _pauseDispatch = true;
            return Task.CompletedTask;
        };
        await Handler(db).HandleAsync(job, Ct);
        await db.SaveChangesAsync(Ct);
        Assert.Empty(_handoffs);
        Assert.Equal(JobDisposition.Held, job.Disposition);
        Assert.Equal(JobStatus.Pending, job.Status);
        Assert.Equal(0, job.Attempts);
        Assert.Equal(due, job.ExecuteAfter);
        Assert.Equal(ResultDeliveryStatus.Queued, (await db.ResultDeliveryIntents.AsNoTracking().SingleAsync(Ct)).Status);

        _beforeHandoff = null;
        var reviewId = await ReleaseReviewAsync(db);
        _pauseDispatch = false;
        await Handler(db).HandleAsync(await ClaimAsync(db, job.Id), Ct);
        await Handler(db).HandleAsync(await ClaimAsync(db, reviewId), Ct);
        Assert.Equal([PublicationContent.FullReview], _handoffs);
        Assert.True(await db.ResultDeliveryIntents.AnyAsync(i => i.Status == ResultDeliveryStatus.Superseded, Ct));
    }

    [Fact]
    public async Task DispatchPauseDoesNotDelayRecoveryOfOwedPlan()
    {
        await using var db = CreateDbContext();
        var attempt = await CompleteAsync(db);
        var job = await PlanAsync(db, attempt);
        _pauseDispatch = true;
        await Handler(db, Timing(7)).HandleAsync(job, Ct);
        var intent = await db.ResultDeliveryIntents.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(attempt.ScorePublishedAtUtc!.Value.AddMinutes(7), intent.DueAtUtc);
        Assert.Empty(_handoffs);
    }

    public override DateTimeOffset GetUtcNow() => new(_now);
    public RefTestManagementContext CreateDbContext() =>
        _dispatch == null ? _database.CreateContext() : _database.CreateContext(_dispatch);
    public void Dispose() => _database.Dispose();

    [Fact]
    public async Task ScoreOnlyNeverReadsTheBankAndRefreshFailureCannotRepeatAcceptance()
    {
        await using var db = CreateDbContext();
        var attempt = await CompleteAsync(db);
        var job = await ClaimAsync(db, await QueueAsync(db, attempt, PublicationContent.Score));
        _failRefresh = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Handler(db).HandleAsync(job, Ct));
        _failRefresh = false;
        _pauseDispatch = true;
        await Handler(db).HandleAsync(job, Ct);
        Assert.Equal([PublicationContent.Score], _handoffs);
        Assert.Equal(0, _questionReads);
        Assert.Equal(1, _refreshes);
        var accepted = await db.ResultDeliveryIntents.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(ResultDeliveryStatus.Accepted, accepted.Status);
        Assert.Equal(_now, accepted.AcceptedAtUtc);
        Assert.Equal(_now, (await db.RefTests.AsNoTracking().SingleAsync(Ct)).ResultsSentAt);
    }

    [Fact]
    public async Task HostShutdownAfterDispatchLeavesAReconciliationRecordAndDoesNotRetry()
    {
        await using var db = CreateDbContext();
        var attempt = await CompleteAsync(db);
        var job = await ClaimAsync(db, await QueueAsync(db, attempt, PublicationContent.Score));
        using var shutdown = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        _afterHandoff = async () =>
        {
            await shutdown.CancelAsync();
            shutdown.Token.ThrowIfCancellationRequested();
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => Handler(db).HandleAsync(job, shutdown.Token));
        _afterHandoff = null;
        await Assert.ThrowsAsync<JobPayloadException>(() => Handler(db).HandleAsync(job, Ct));
        Assert.Equal([PublicationContent.Score], _handoffs);
        Assert.Equal(ResultDeliveryStatus.Reconciliation,
            (await db.ResultDeliveryIntents.AsNoTracking().SingleAsync(Ct)).Status);
        Assert.Null((await db.RefTests.AsNoTracking().SingleAsync(Ct)).ResultsSentAt);
    }

    [Fact]
    public async Task EarlyClaimWaitsForTheIntentDueTimeWithoutConsumingARetry()
    {
        await using var db = CreateDbContext();
        var attempt = await CompleteAsync(db);
        var due = _now.AddMinutes(10);
        var id = await QueueAsync(db, attempt, PublicationContent.Score, due: due);
        var job = await ClaimAsync(db, id);
        await Handler(db).HandleAsync(job, Ct);
        Assert.Equal(JobStatus.Pending, job.Status);
        Assert.Equal(0, job.Attempts);
        Assert.Equal(due, job.ExecuteAfter);
        Assert.Empty(_handoffs);
        await db.SaveChangesAsync(Ct);
        _now = due;
        await Handler(db).HandleAsync(await ClaimAsync(db, id), Ct);
        Assert.Equal([PublicationContent.Score], _handoffs);
    }

    [Fact]
    public async Task PublishingReviewDuringScoreRenderingSupersedesWithoutBroadeningTheClaim()
    {
        await using var db = CreateDbContext();
        var attempt = await CompleteAsync(db);
        var job = await ClaimAsync(db, await QueueAsync(db, attempt, PublicationContent.Score));
        Guid review = default;
        _beforeHandoff = async () =>
        {
            await using var other = CreateDbContext();
            var score = await other.ResultDeliveryIntents.SingleAsync(Ct);
            score.Supersede(_now);
            review = await ReleaseReviewAsync(other);
        };
        await Handler(db).HandleAsync(job, Ct);
        Assert.Empty(_handoffs);
        Assert.Equal(0, _questionReads);
        _beforeHandoff = null;
        await Handler(db).HandleAsync(await ClaimAsync(db, review), Ct);
        await Handler(db).HandleAsync(job, Ct);
        Assert.Equal([PublicationContent.FullReview], _handoffs);
        Assert.Equal(1, _questionReads);
    }

    [Fact]
    public async Task ReviewWaitsForInFlightScoreAndSendsOneFollowUpAfterAcceptance()
    {
        await using var db = CreateDbContext();
        var attempt = await CompleteAsync(db);
        var job = await ClaimAsync(db, await QueueAsync(db, attempt, PublicationContent.Score));
        Guid review = default;
        _afterHandoff = async () =>
        {
            await using var other = CreateDbContext();
            Assert.Equal(ResultDeliveryStatus.InFlight, (await other.ResultDeliveryIntents.SingleAsync(Ct)).Status);
            review = await ReleaseReviewAsync(other);
            var held = await ClaimAsync(other, review);
            await Handler(other).HandleAsync(held, Ct);
            Assert.Equal(JobStatus.Pending, held.Status);
            Assert.Equal(0, held.Attempts);
            Assert.Equal(0, _questionReads);
            await other.SaveChangesAsync(Ct);
        };
        await Handler(db).HandleAsync(job, Ct);
        _afterHandoff = null;
        _now = _now.AddMinutes(1);
        var followUp = await ClaimAsync(db, review);
        await Handler(db).HandleAsync(followUp, Ct);
        await Handler(db).HandleAsync(followUp, Ct);
        Assert.Equal([PublicationContent.Score, PublicationContent.FullReview], _handoffs);
        Assert.Equal(2, await db.ResultDeliveryIntents.CountAsync(d => d.Status == ResultDeliveryStatus.Accepted, Ct));
    }

    [Fact]
    public async Task ReclaimOfAnAbandonedHandoffRequiresReconciliationInsteadOfAnotherSend()
    {
        await using var db = CreateDbContext();
        var attempt = await CompleteAsync(db);
        var id = await QueueAsync(db, attempt, PublicationContent.Score);
        await ClaimAsync(db, id);
        (await db.ResultDeliveryIntents.SingleAsync(Ct)).StartDispatch(_now);
        await db.SaveChangesAsync(Ct);
        _now = _now.AddMinutes(6);
        var reclaimed = await ClaimAsync(db, id);
        await Assert.ThrowsAsync<JobPayloadException>(() => Handler(db).HandleAsync(reclaimed, Ct));
        Assert.Empty(_handoffs);
        Assert.Equal(ResultDeliveryStatus.Reconciliation,
            (await db.ResultDeliveryIntents.AsNoTracking().SingleAsync(Ct)).Status);
    }

    [Fact]
    public async Task ManualScoreAndAutomaticReviewBothRenderedBeforeDispatchCannotCrossTheHandoffTogether()
    {
        _dispatch = new DispatchCheck();
        await using var db = CreateDbContext();
        await using var other = CreateDbContext();
        var attempt = await CompleteAsync(db);
        var manualId = await QueueAsync(db, attempt, PublicationContent.Score, Guid.NewGuid());
        var reviewId = await ReleaseReviewAsync(db);
        var manual = await ClaimAsync(db, manualId);
        var review = await ClaimAsync(other, reviewId);
        var rendered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var resume = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _beforeHandoff = () =>
        {
            rendered.SetResult();
            return resume.Task.WaitAsync(Ct);
        };
        var scorePass = Handler(db).HandleAsync(manual, Ct);
        await Task.WhenAny(rendered.Task, scorePass);
        Assert.True(rendered.Task.IsCompletedSuccessfully);
        _beforeHandoff = null;
        _afterHandoff = async () =>
        {
            // Both messages rendered. Let the score make its final decision during review delivery.
            resume.SetResult();
            await scorePass;
            Assert.Equal(JobStatus.Pending, manual.Status);
            await db.SaveChangesAsync(Ct);
        };
        await Handler(other).HandleAsync(review, Ct);
        _afterHandoff = null;
        _now = _now.AddMinutes(1);
        await Handler(db).HandleAsync(await ClaimAsync(db, manualId), Ct);
        Assert.Equal([PublicationContent.FullReview], _handoffs);
        Assert.Equal(1, _dispatch.Count);
        Assert.Equal(ResultDeliveryStatus.Canceled, (await db.ResultDeliveryIntents.AsNoTracking()
            .SingleAsync(d => d.Content == PublicationContent.Score, Ct)).Status);
    }

    [Fact]
    public async Task EarlierJobCannotDispatchAfterItsLeaseHasMovedToAnotherWorker()
    {
        await using var db = CreateDbContext();
        var attempt = await CompleteAsync(db);
        var id = await QueueAsync(db, attempt, PublicationContent.Score);
        var initial = await ClaimAsync(db, id);
        await using var next = CreateDbContext();
        Job? winner = null;
        _beforeHandoff = async () =>
        {
            _now = _now.AddMinutes(6);
            winner = await ClaimAsync(next, id);
        };
        await Assert.ThrowsAsync<InvalidOperationException>(() => Handler(db).HandleAsync(initial, Ct));
        Assert.Empty(_handoffs);
        _beforeHandoff = null;
        Assert.NotNull(winner);
        await Handler(next).HandleAsync(winner, Ct);
        Assert.Equal([PublicationContent.Score], _handoffs);
    }

    [Theory]
    [InlineData(true, false, ResultDeliveryStatus.Reconciliation)]
    [InlineData(false, false, ResultDeliveryStatus.Canceled)]
    [InlineData(false, true, ResultDeliveryStatus.Queued)]
    [InlineData(true, true, ResultDeliveryStatus.InFlight)]
    public async Task ExhaustedFirstLeaseReconcilesOnlyOrphanedWork(bool handedOff, bool activeDuplicate,
        ResultDeliveryStatus expected)
    {
        await using var db = CreateDbContext();
        var attempt = await CompleteAsync(db);
        var job = await ClaimAsync(db, await QueueAsync(db, attempt, PublicationContent.Score));
        if (handedOff)
            (await db.ResultDeliveryIntents.SingleAsync(Ct)).StartDispatch(_now);
        _now = _now.AddMinutes(6);
        if (activeDuplicate)
        {
            var duplicate = Job.Create(JobType.ResultEmail, job.Payload, now: _now, refTestId: attempt.Id);
            if (handedOff)
                duplicate.MarkAsProcessing(TimeSpan.FromMinutes(5), _now);
            db.Jobs.Add(duplicate);
        }
        await db.SaveChangesAsync(Ct);

        var queue = new EfJobQueueStore(db, NullLogger<EfJobQueueStore>.Instance, this);
        var failed = await BackgroundJobService.FailExpiredFinalAttemptJobsAsync(
            queue, new EfPersonalDataExportRequestCleanup(db), NullLogger.Instance, 1, 10, Ct, this, this);
        Assert.Equal(1, failed);
        Assert.Equal(JobStatus.Failed, job.Status);
        Assert.Equal(expected, (await db.ResultDeliveryIntents.AsNoTracking().SingleAsync(Ct)).Status);
        Assert.Empty(_handoffs);
    }

    [Fact]
    public async Task AutomaticOptOutStopsDeliveryButTwoExplicitRequestsRemainDistinct()
    {
        await using var db = CreateDbContext();
        var attempt = await CompleteAsync(db);
        var automatic = await ClaimAsync(db, await QueueAsync(db, attempt, PublicationContent.Score));
        attempt.UpdateNotificationSettings(sendResultsAutomatically: false);
        await db.SaveChangesAsync(Ct);
        await Handler(db).HandleAsync(automatic, Ct);
        Assert.Empty(_handoffs);
        Assert.Equal(ResultDeliveryStatus.Canceled, (await db.ResultDeliveryIntents.AsNoTracking().SingleAsync(Ct)).Status);
        for (var i = 0; i < 2; i++)
        {
            var manual = await ClaimAsync(db, await QueueAsync(db, attempt, PublicationContent.Score, Guid.NewGuid()));
            await Handler(db).HandleAsync(manual, Ct);
            await Handler(db).HandleAsync(manual, Ct);
        }
        Assert.Equal([PublicationContent.Score, PublicationContent.Score], _handoffs);
    }

    [Fact]
    public async Task RecipientChangeAtHandoffForcesFreshRenderingOnTheSameJob()
    {
        await using var db = CreateDbContext();
        var attempt = await CompleteAsync(db);
        var job = await ClaimAsync(db, await QueueAsync(db, attempt, PublicationContent.Score));
        _beforeHandoff = async () =>
        {
            await using var other = CreateDbContext();
            await other.RefTests.ExecuteUpdateAsync(b => b.SetProperty(t => t.Email, "changed@example.invalid")
                .SetProperty(t => t.Version, t => t.Version + 1), Ct);
        };
        await Handler(db).HandleAsync(job, Ct);
        Assert.Empty(_handoffs);
        Assert.Equal(JobStatus.Pending, job.Status);
        await db.SaveChangesAsync(Ct);
        _beforeHandoff = null;
        await Handler(db).HandleAsync(await ClaimAsync(db, job.Id), Ct);
        Assert.Equal([PublicationContent.Score], _handoffs);
    }

    [Theory]
    [InlineData("missing-question")]
    [InlineData("missing-selected-answer")]
    [InlineData("missing-correctness")]
    [InlineData("empty-phrase")]
    [InlineData("wrong-total")]
    public async Task MissingAnswerKeyIsRetryableAndDoesNotAdvanceTheDelivery(string fault)
    {
        await using var db = CreateDbContext();
        await CompleteAsync(db);
        var job = await ClaimAsync(db, await ReleaseReviewAsync(db));
        _bankFault = fault;
        await Assert.ThrowsAsync<InvalidOperationException>(() => Handler(db).HandleAsync(job, Ct));
        Assert.Empty(_handoffs);
        Assert.Equal(ResultDeliveryStatus.Queued, (await db.ResultDeliveryIntents.AsNoTracking().SingleAsync(Ct)).Status);
        _bankFault = null;
        await Handler(db).HandleAsync(job, Ct);
        Assert.Equal([PublicationContent.FullReview], _handoffs);
    }

    [Fact]
    public async Task AJobWithoutALiveClaimOrMatchingContentCannotDispatch()
    {
        await using var db = CreateDbContext();
        var attempt = await CompleteAsync(db);
        var id = await QueueAsync(db, attempt, PublicationContent.Score);
        var pending = await db.Jobs.SingleAsync(Ct);
        Assert.Equal(id, pending.Id);
        await Assert.ThrowsAsync<InvalidOperationException>(() => Handler(db).HandleAsync(pending, Ct));

        var payload = JobPayload.Deserialize<ResultEmailPayload>(pending, NullLogger.Instance);
        var changed = payload with { Content = PublicationContent.FullReview };
        var forged = Job.Create(JobType.ResultEmail, JsonSerializer.Serialize(changed), now: _now, refTestId: attempt.Id);
        db.Jobs.Add(forged);
        await db.SaveChangesAsync(Ct);
        var claimed = await ClaimAsync(db, forged.Id);
        await Assert.ThrowsAsync<UnboundResultPayloadException>(() => Handler(db).HandleAsync(claimed, Ct));
        Assert.Empty(_handoffs);
        Assert.Equal(0, _questionReads);
        Assert.Equal(ResultDeliveryStatus.Queued, (await db.ResultDeliveryIntents.AsNoTracking().SingleAsync(Ct)).Status);
    }

    [Fact]
    public async Task OutageDefersPlanningAndRestartUsesTheOriginalReleaseTimeOnlyOnce()
    {
        await using var db = CreateDbContext();
        var attempt = await CompleteAsync(db);
        var plan = await PlanAsync(db, attempt);
        var unavailable = Timing(0, () => throw new InvalidOperationException("Settings unavailable."));
        await Handler(db, unavailable).HandleAsync(plan, Ct);
        Assert.Equal(JobStatus.Pending, plan.Status);
        Assert.Equal(0, plan.Attempts);
        Assert.True(plan.ExecuteAfter > _now);
        Assert.False(await db.ResultDeliveryIntents.AnyAsync(Ct));
        await db.SaveChangesAsync(Ct);

        _now = plan.ExecuteAfter;
        await using var restarted = CreateDbContext();
        var reclaimed = await ClaimAsync(restarted, plan.Id);
        await Handler(restarted, Timing(12)).HandleAsync(reclaimed, Ct);
        await Handler(restarted, Timing(90)).HandleAsync(reclaimed, Ct);
        var intent = await restarted.ResultDeliveryIntents.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(attempt.ScorePublishedAtUtc!.Value.AddMinutes(12), intent.DueAtUtc);
        Assert.Equal(ResultDeliveryStatus.Queued, intent.Status);
        var dispatch = await restarted.Jobs.SingleAsync(j => j.Id != plan.Id, Ct);
        Assert.Equal(intent.DueAtUtc, dispatch.ExecuteAfter);
        Assert.Equal(ResultEmailPayloadFactory.For(intent),
            JobPayload.Deserialize<ResultEmailPayload>(dispatch, NullLogger.Instance));
        Assert.Empty(_handoffs);
        Assert.Equal(0, _questionReads);
        Assert.Null((await restarted.RefTests.AsNoTracking().SingleAsync(Ct)).ResultsSentAt);
        await Handler(restarted).HandleAsync(await ClaimAsync(restarted, dispatch.Id), Ct);
        Assert.Equal([PublicationContent.Score], _handoffs);
    }

    [Fact]
    public async Task CompetingRecoveryPreservesTheWinningIntentAndDispatch()
    {
        await using var db = CreateDbContext();
        var attempt = await CompleteAsync(db);
        var first = await PlanAsync(db, attempt);
        await using var other = CreateDbContext();
        var second = await PlanAsync(other, attempt);
        var delayed = Timing(55, () => Handler(other, Timing(7)).HandleAsync(second, Ct));
        await Handler(db, delayed).HandleAsync(first, Ct);
        var intent = await db.ResultDeliveryIntents.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(attempt.ScorePublishedAtUtc!.Value.AddMinutes(7), intent.DueAtUtc);
        var dispatch = await db.Jobs.SingleAsync(j => j.Id != first.Id && j.Id != second.Id, Ct);
        Assert.Equal(intent.DueAtUtc, dispatch.ExecuteAfter);
        Assert.Empty(_handoffs);
    }

    [Fact]
    public async Task FailedDispatchInsertRollsBackRecoveryAndRetryCanPlanAgain()
    {
        await using var db = CreateDbContext();
        var attempt = await CompleteAsync(db);
        var plan = await PlanAsync(db, attempt);
        await db.Database.ExecuteSqlRawAsync("""
            CREATE TRIGGER reject_dispatch BEFORE INSERT ON Jobs
            BEGIN SELECT RAISE(ABORT, 'test rejection'); END;
            """, Ct);
        await Assert.ThrowsAsync<DbUpdateException>(() => Handler(db, Timing(9)).HandleAsync(plan, Ct));
        Assert.False(await db.ResultDeliveryIntents.AnyAsync(Ct));
        Assert.Equal(1, await db.Jobs.CountAsync(Ct));
        await db.Database.ExecuteSqlRawAsync("DROP TRIGGER reject_dispatch", Ct);
        await Handler(db, Timing(9)).HandleAsync(plan, Ct);
        Assert.Equal(1, await db.ResultDeliveryIntents.CountAsync(Ct));
        Assert.Equal(2, await db.Jobs.CountAsync(Ct));
        Assert.Empty(_handoffs);
    }

    [Fact]
    public async Task LaterReviewReleaseCoalescesIntoOneFullReviewWithoutAPlanningHandoff()
    {
        await using var db = CreateDbContext();
        var attempt = await CompleteAsync(db);
        var plan = await PlanAsync(db, attempt);
        var timing = Timing(5, async () =>
        {
            await using var other = CreateDbContext();
            var current = await other.RefTests.SingleAsync(Ct);
            current.ApplyPublication(current.PublicationState! with { Review = new(_now, PublicationTrigger.Manual, null) });
            await other.SaveChangesAsync(Ct);
        });
        await Handler(db, timing).HandleAsync(plan, Ct);
        var intent = await db.ResultDeliveryIntents.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(PublicationContent.FullReview, intent.Content);
        Assert.Equal(_now.AddMinutes(5), intent.DueAtUtc);
        Assert.Equal(2, await db.Jobs.CountAsync(Ct));
        Assert.Empty(_handoffs);
        Assert.Equal(0, _questionReads);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WithdrawalOrOptOutWhileSettingsLoadRetiresThePlan(bool withdrawal)
    {
        await using var db = CreateDbContext();
        var attempt = await CompleteAsync(db);
        var plan = await PlanAsync(db, attempt);
        var timing = Timing(5, async () =>
        {
            await using var other = CreateDbContext();
            var current = await other.RefTests.SingleAsync(Ct);
            if (withdrawal)
                current.Anonymize();
            else
                current.UpdateNotificationSettings(sendResultsAutomatically: false);
            await other.SaveChangesAsync(Ct);
        });
        await Handler(db, timing).HandleAsync(plan, Ct);
        Assert.False(await db.ResultDeliveryIntents.AnyAsync(Ct));
        Assert.Equal(1, await db.Jobs.CountAsync(Ct));
        Assert.Empty(_handoffs);
    }

    [Fact]
    public async Task SupersededCompletionAndUnreleasedContentCannotCreateAnIntent()
    {
        await using var db = CreateDbContext();
        var attempt = await CompleteAsync(db);
        var superseded = await PlanAsync(db, attempt, completion: Guid.NewGuid());
        var held = await PlanAsync(db, attempt, PublicationContent.FullReview);
        await Handler(db, Timing(5)).HandleAsync(superseded, Ct);
        await Handler(db, Timing(5)).HandleAsync(held, Ct);
        Assert.False(await db.ResultDeliveryIntents.AnyAsync(Ct));
        Assert.Equal(2, await db.Jobs.CountAsync(Ct));
        Assert.Empty(_handoffs);
    }

    [Fact]
    public async Task RecoveryCombinesAnExistingScoreWithoutRestartingItsDelay()
    {
        await using var db = CreateDbContext();
        var attempt = await CompleteAsync(db);
        var plan = await PlanAsync(db, attempt, PublicationContent.FullReview);
        var due = _now.AddMinutes(4);
        await QueueAsync(db, attempt, PublicationContent.Score, due: due);
        attempt.ApplyPublication(attempt.PublicationState! with { Review = new(_now, PublicationTrigger.Manual, null) });
        await db.SaveChangesAsync(Ct);

        await Handler(db, Timing(29)).HandleAsync(plan, Ct);
        var deliveries = await db.ResultDeliveryIntents.AsNoTracking().ToListAsync(Ct);
        Assert.Equal(ResultDeliveryStatus.Superseded,
            Assert.Single(deliveries, d => d.Content == PublicationContent.Score).Status);
        var review = Assert.Single(deliveries, d => d.Content == PublicationContent.FullReview);
        Assert.Equal(due, review.DueAtUtc);
        Assert.Equal(ResultDeliveryStatus.Queued, review.Status);
        Assert.Empty(_handoffs);
    }

    [Fact]
    public async Task ReplayedPlanNeverReactivatesACanceledDelivery()
    {
        await using var db = CreateDbContext();
        var attempt = await CompleteAsync(db);
        var plan = await PlanAsync(db, attempt);
        await Handler(db, Timing(25)).HandleAsync(plan, Ct);
        var intent = await db.ResultDeliveryIntents.SingleAsync(Ct);
        intent.Cancel(_now);
        (await db.Jobs.SingleAsync(j => j.Id != plan.Id, Ct)).Cancel("test", _now);
        await db.SaveChangesAsync(Ct);
        await Handler(db, Timing(5)).HandleAsync(plan, Ct);
        Assert.Equal(ResultDeliveryStatus.Canceled, (await db.ResultDeliveryIntents.AsNoTracking().SingleAsync(Ct)).Status);
        Assert.Equal(2, await db.Jobs.CountAsync(Ct));
        Assert.Empty(_handoffs);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyRetryOrAbandonedClaimCannotBecomeANewSend(bool maintenance)
    {
        await using var db = CreateDbContext();
        var attempt = await CompleteAsync(db, adopt: true);
        var due = _now.AddMinutes(-10);
        var job = Job.Create(JobType.ResultEmail, JsonSerializer.Serialize(ResultEmailPayloadFactory.For(attempt)),
            due, now: due, refTestId: attempt.Id);
        job.MarkAsProcessing(TimeSpan.FromMinutes(1), due);
        if (!maintenance) job.MarkAsFailed("Unknown outcome", 3, due);
        db.Jobs.Add(job);
        await db.SaveChangesAsync(Ct);

        _pauseDispatch = maintenance;
        var queue = new EfJobQueueStore(db, NullLogger<EfJobQueueStore>.Instance, this);
        var claim = await queue.ClaimJobAsync(job.Id, 3, TimeSpan.FromMinutes(5), Ct, maintenance);
        await Handler(db).HandleAsync(Assert.IsType<Job>(claim), Ct);
        await queue.SaveChangesAsync(Ct);
        Assert.Equal(JobDisposition.ReconciliationRequired, (await db.Jobs.AsNoTracking().SingleAsync(Ct)).Disposition);
        Assert.False(await db.ResultDeliveryIntents.AnyAsync(Ct));
        Assert.Empty(_handoffs);
    }

    [Fact]
    public async Task LegacyJobConvertsAtMostOnceWithTheOriginalDueTimeAndAdoptedDisclosure()
    {
        await using var db = CreateDbContext();
        var attempt = await CompleteAsync(db, adopt: true);
        var due = _now.AddMinutes(-5);
        var legacy = ResultEmailPayloadFactory.For(attempt);
        var job = Job.Create(JobType.ResultEmail, JsonSerializer.Serialize(legacy), due, now: due, refTestId: attempt.Id);
        db.Jobs.Add(job);
        await db.SaveChangesAsync(Ct);
        var claimed = await ClaimAsync(db, job.Id);
        await Handler(db).HandleAsync(claimed, Ct);
        await Handler(db).HandleAsync(claimed, Ct);
        Assert.Empty(_handoffs);
        var intent = await db.ResultDeliveryIntents.AsNoTracking().SingleAsync(Ct);
        Assert.Equal(PublicationContent.Score, intent.Content);
        Assert.Equal(due, intent.DueAtUtc);
        var replacement = await db.Jobs.SingleAsync(j => j.Id != job.Id, Ct);
        Assert.Equal(due, replacement.ExecuteAfter);
        using var wire = JsonDocument.Parse(replacement.Payload);
        Assert.Equal(["completionId", "content", "intentId", "refTestId", "version"],
            wire.RootElement.EnumerateObject().Select(field => field.Name).Order(StringComparer.Ordinal));
        Assert.Equal(ResultEmailPayloadFactory.For(intent), JobPayload.Deserialize<ResultEmailPayload>(replacement, NullLogger.Instance));
        await Handler(db).HandleAsync(await ClaimAsync(db, replacement.Id), Ct);
        Assert.Equal([PublicationContent.Score], _handoffs);
        Assert.Equal(0, _questionReads);
    }

    [Theory]
    [InlineData("ambiguous")]
    [InlineData("different-completion")]
    [InlineData("opted-out")]
    public async Task UnprovenLegacyWorkCannotAuthorizeFullReviewOrQueueAReplacement(string reason)
    {
        await using var db = CreateDbContext();
        var attempt = await CompleteAsync(db, adopt: true, ambiguous: reason == "ambiguous");
        if (reason == "opted-out")
            attempt.UpdateNotificationSettings(sendResultsAutomatically: false);
        var legacy = ResultEmailPayloadFactory.For(attempt);
        if (reason == "different-completion")
            legacy = legacy with { CompletionId = Guid.NewGuid() };
        var job = Job.Create(JobType.ResultEmail, JsonSerializer.Serialize(legacy), now: _now, refTestId: attempt.Id);
        db.Jobs.Add(job);
        await db.SaveChangesAsync(Ct);
        var claimed = await ClaimAsync(db, job.Id);
        await Assert.ThrowsAsync<UnboundResultPayloadException>(() => Handler(db).HandleAsync(claimed, Ct));
        Assert.False(await db.ResultDeliveryIntents.AnyAsync(Ct));
        Assert.Empty(_handoffs);
    }

    private async Task<RefTest> CompleteAsync(RefTestManagementContext db, bool adopt = false, bool ambiguous = false)
    {
        var title = RefTestTitle.Create("Delivery");
        var at = _now.AddHours(-1);
        var attempt = RefTest.Create(title.Id, "Test", "Fixture", "test@example.invalid", 1, 30, ["q1"],
            false, true, now: at, scoringPolicy: RefTestScoringPolicy.Confirm(new(), at));
        if (!adopt)
            attempt.FreezePublication(RefTestPublicationDefaults.Freeze(false, at));
        attempt.AcceptPrivacyNotice("v1", at);
        attempt.Start("v1", at);
        attempt.Complete(1, 1, 1, 100, ["a1"], [], [], now: at);
        if (adopt)
            attempt.AdoptPublication(RefTestPublicationDefaults.Adopt(false, true, _now),
                new(attempt.CompletionId!.Value, new(_now, PublicationTrigger.Adoption, null)), ambiguous);
        else
            attempt.ApplyPublication(new(attempt.CompletionId!.Value, new(at, PublicationTrigger.Completion, null)));
        db.AddRange(title, attempt);
        await db.SaveChangesAsync(Ct);
        return attempt;
    }

    private async Task<Guid> ReleaseReviewAsync(RefTestManagementContext db)
    {
        var attempt = await db.RefTests.SingleAsync(Ct);
        attempt.ApplyPublication(attempt.PublicationState! with { Review = new(_now, PublicationTrigger.Manual, null) });
        return await QueueAsync(db, attempt, PublicationContent.FullReview);
    }

    private async Task<Guid> QueueAsync(RefTestManagementContext db, RefTest attempt, PublicationContent content,
        Guid? requestId = null, DateTime? due = null)
    {
        var intent = new ResultDeliveryIntent(attempt.Id, attempt.PublicationKey!.Value, content, _now, due ?? _now, requestId);
        db.ResultDeliveryIntents.Add(intent);
        var job = Job.Create(JobType.ResultEmail, JsonSerializer.Serialize(ResultEmailPayloadFactory.For(intent)),
            now: _now, refTestId: attempt.Id);
        db.Jobs.Add(job);
        await db.SaveChangesAsync(Ct);
        return job.Id;
    }

    private async Task<Job> ClaimAsync(RefTestManagementContext db, Guid id)
    {
        var queue = new EfJobQueueStore(db, NullLogger<EfJobQueueStore>.Instance, this);
        return Assert.IsType<Job>(await queue.ClaimJobAsync(id, 3, TimeSpan.FromMinutes(5), Ct));
    }

    private async Task<Job> PlanAsync(RefTestManagementContext db, RefTest attempt,
        PublicationContent content = PublicationContent.Score, Guid? completion = null)
    {
        var plan = ResultEmailPayload.Plan(attempt.Id, completion ?? attempt.PublicationKey!.Value, content);
        await Queue(db).EnqueueResultEmailAsync(plan, cancellationToken: Ct);
        var id = await db.Jobs.Where(j => j.Status == JobStatus.Pending).Select(j => j.Id).SingleAsync(Ct);
        return await ClaimAsync(db, id);
    }

    private static ISettingsReader Timing(int minutes, Func<Task>? duringRead = null)
    {
        return Proxy<ISettingsReader>((_, _) => Read());

        async Task<SettingsSnapshot> Read()
        {
            if (duringRead != null)
                await duringRead();
            var defaults = SettingsBaseline.Default;
            return SettingsResolver.Resolve(defaults with { Values = defaults.Values with { DelayMinutes = minutes } },
                1, ImmutableDictionary<SettingId, SettingValue>.Empty);
        }
    }

    private JobEnqueueService Queue(RefTestManagementContext db, ISettingsReader? reader = null) =>
        new(db, new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider()),
            NullLogger<JobEnqueueService>.Instance, this, settingsReader: reader);

    private ResultEmailJobHandler Handler(RefTestManagementContext db, ISettingsReader? reader = null)
    {
        var queue = Queue(db, reader);
        var bank = Proxy<IIhfRulesQuestionsService>((method, _) =>
        {
            Assert.Equal(nameof(IIhfRulesQuestionsService.GetQuestionsByIdAsync), method);
            _questionReads++;
            if (_bankFault == "missing-question")
                return Task.FromResult(new List<Question>());
            var phrase = new Dictionary<string, string> { ["en"] = _bankFault == "empty-phrase" ? " " : "Example" };
            var answer = _bankFault == "missing-selected-answer" ? "other" : "a1";
            var answers = new List<Answer> { new(answer, phrase) { IsCorrect = _bankFault != "missing-correctness" } };
            if (_bankFault == "wrong-total")
                answers.Add(new Answer("a2", phrase) { IsCorrect = true });
            return Task.FromResult(new List<Question> { new("q1", phrase, answers) });
        });
        var mail = Proxy<IEmailService>((method, args) => SendAsync(method, args));
        var refresh = Proxy<IRefTestSubscriptionService>((method, _) =>
        {
            Assert.Equal(nameof(IRefTestSubscriptionService.PublishResultSentAsync), method);
            _refreshes++;
            return _failRefresh ? Task.FromException(new InvalidOperationException("Refresh failed.")) : Task.CompletedTask;
        });
        var features = FeatureCreationTests.Access(Proxy<ISettingsStore>((_, _) =>
            FeatureCreationTests.Access(SettingsBaseline.Default.Values with
            {
                Features = FeatureSelection.Defaults.With(SettingId.FeatureDispatchResults, !_pauseDispatch)
            }).ReadAsync(Ct)));
        return new ResultEmailJobHandler(mail, bank, db, refresh, NullLogger<ResultEmailJobHandler>.Instance,
            this, queue, this, features);
    }

    private async Task<bool> SendAsync(string method, object?[] args)
    {
        var content = method switch
        {
            nameof(IEmailService.SendRefTestScoreAsync) => PublicationContent.Score,
            nameof(IEmailService.SendRefTestResultsAsync) => PublicationContent.FullReview,
            _ => throw new NotSupportedException()
        };
        if (_beforeHandoff != null)
            await _beforeHandoff();
        var check = Assert.IsType<Func<CancellationToken, Task<bool>>>(args[^1]);
        if (!await check(Ct))
            return false;
        await using var db = CreateDbContext();
        Assert.Equal((await db.RefTests.AsNoTracking().SingleAsync(Ct)).Email, args[2]);
        _handoffs.Add(content);
        if (_afterHandoff != null)
            await _afterHandoff();
        return true;
    }

    private static T Proxy<T>(Func<string, object?[], object> call) where T : class
    {
        var service = DispatchProxy.Create<T, ExamSessionFixture.ServiceProxy>();
        ((ExamSessionFixture.ServiceProxy)(object)service).Call = call;
        return service;
    }

    private sealed class DispatchCheck : SaveChangesInterceptor
    {
        public int Count { get; private set; }

        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            var db = eventData.Context!;
            if (db.ChangeTracker.Entries<ResultDeliveryIntent>().Any(e =>
                e.State == EntityState.Modified && e.Entity.Status == ResultDeliveryStatus.InFlight))
            {
                Assert.Equal(IsolationLevel.Serializable, db.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel);
                Count++;
            }
            return ValueTask.FromResult(result);
        }
    }
}
