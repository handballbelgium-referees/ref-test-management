using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionFixture;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class PublicationCommandTests : IDisposable
{
    private readonly ExamSessionFixture _fixture = new() { Now = new DateTimeOffset(2031, 2, 1, 8, 0, 0, TimeSpan.Zero) };
    private readonly EphemeralDataProtectionProvider _keys = new();
    private readonly RefTestManagementContext _db;
    private readonly List<Guid> _refreshed = [];
    private bool _allowReview = true;
    private bool _failRefresh;
    private DateTime Now => _fixture.Now.UtcDateTime;

    public PublicationCommandTests() => _db = _fixture.CreateDbContext();

    public void Dispose()
    {
        _db.Dispose();
        _fixture.Dispose();
    }

    private PublishResultsHandler Handler(string actor = "first", Func<Task>? beforeLoad = null,
        ISettingsReader? settings = null)
    {
        var jobs = new JobEnqueueService(_db, new RefTestInvitationTokenProtection(_keys),
            NullLogger<JobEnqueueService>.Instance, _fixture);
        var protector = _keys.CreateProtector("test");
        IPublicationUnitOfWork Open()
        {
            var work = new EfPublicationUnitOfWork(_fixture, jobs);
            return beforeLoad is null ? work : new InterleavedRead(work, beforeLoad);
        }

        return new(Open, new EmailConfiguration(), _fixture, actor,
            (review, _) => Task.FromResult(!review || _allowReview), protector.Protect, protector.Unprotect,
            (_, ids, _) =>
            {
                _refreshed.AddRange(ids);
                return _failRefresh ? Task.FromException(new InvalidOperationException()) : Task.CompletedTask;
            }, settings: settings);
    }

    private async Task<PublicationScope> Seed(int count = 1, bool closed = false, bool leaveLastPending = false)
    {
        var start = Now.AddHours(-2);
        var deadline = Now.AddHours(-1);
        var schedule = new RefTestSchedule(InvitationMode.Disabled, null, start, deadline, "UTC");
        var policy = new PublicationPolicy(new(PublicationMode.Manual,
            closed ? PublicationMode.SessionClose : PublicationMode.Manual), true, PublicationOrigin.Override, start, 1);
        var scoring = RefTestScoringPolicy.Confirm(new(), start);
        var title = RefTestTitle.Create("Manual publication");
        var session = ExamSession.Create(Guid.NewGuid(), "Publication", title.Id,
            new(1, 20, ExamQuestionSelection.SharedRandom, [], ["q"], false, true, null,
                schedule, scoringPolicy: scoring, publicationPolicy: policy), start);
        var rows = new List<ExamSessionEntry>();
        for (var i = 0; i < count; i++)
        {
            var entry = session.AddEntry(session.CreationRequestId, Guid.NewGuid(), i + 1, start);
            var attempt = RefTest.Create(title.Id, "Synthetic", "Fixture", "test@example.invalid", 1, 20,
                ["q"], false, true, now: start, schedule: schedule, scoringPolicy: scoring);
            entry.LinkAttempt(attempt, start);
            attempt.FreezePublication(policy);
            attempt.AcceptPrivacyNotice("v1", start);
            attempt.Start("v1", start);
            if (!leaveLastPending || i < count - 1)
                attempt.Complete(0, 0, 1, 0, [], ["q"], [], now: start.AddMinutes(2));
            _db.Add(attempt);
            rows.Add(entry);
        }
        _db.AddRange(rows);
        _db.AddRange(session, title, session.ConfirmSubmission(session.CreationRequestId, ExamSessionOperation.Create, rows, start));
        session.LockRoster(start);
        if (closed)
            _db.Add(session.ClosePublication(SessionPublicationWindow.Calculate(deadline, []), deadline));
        await _db.SaveChangesAsync(Cancellation);
        _db.ChangeTracker.Clear();
        return new(session.Id, true, ReleaseAction.Score);
    }

    private static async Task ErrorCode(string expected, Func<Task> command)
    {
        var error = await Assert.ThrowsAsync<PublicationCommandException>(command);
        Assert.Equal("REFTEST_PUBLICATION_" + expected, error.Code);
    }

    [Theory]
    [InlineData(0, 25)]
    [InlineData(25, 0)]
    public async Task Changed_delivery_delay_invalidates_preview_before_any_release(int priorMinutes, int nextMinutes)
    {
        var scope = await Seed();
        var request = Guid.NewGuid();
        var prior = new CreationSettings(SettingsBaseline.Default.Values with { DelayMinutes = priorMinutes });
        var reviewed = await Handler(settings: prior).PreviewAsync(scope, 20, 0, Cancellation);
        var next = new CreationSettings(SettingsBaseline.Default.Values with { DelayMinutes = nextMinutes });
        await ErrorCode("STALE", () => Handler(settings: next)
            .PublishAsync(scope, request, reviewed.Fingerprint, Cancellation));
        Assert.False(await _db.PublicationReceipts.AnyAsync(Cancellation));
        Assert.False(await _db.ResultDeliveryIntents.AnyAsync(Cancellation));
        Assert.False(await _db.Jobs.AnyAsync(Cancellation));
        Assert.False(await _db.RefTests.AnyAsync(t => t.ScorePublishedAtUtc != null, Cancellation));
        Assert.Empty(_refreshed);

        var fresh = await Handler(settings: next).PreviewAsync(scope, 20, 0, Cancellation);
        var confirmed = await Handler(settings: next).PublishAsync(scope, request, fresh.Fingerprint, Cancellation);
        Assert.Equal(1, confirmed.ScoresReleased);
        Assert.Equal(Now.AddMinutes(nextMinutes), (await _db.ResultDeliveryIntents.SingleAsync(Cancellation)).DueAtUtc);
        Assert.Equal(Now.AddMinutes(nextMinutes), (await _db.Jobs.SingleAsync(Cancellation)).ExecuteAfter);

        // A committed receipt is safe to replay even if a later settings read would fail.
        var unavailable = new CreationSettings(null);
        var replay = await Handler(settings: unavailable).PublishAsync(scope, request, fresh.Fingerprint, Cancellation);
        Assert.True(replay.Replayed);
        Assert.Equal(0, unavailable.Reads);
        Assert.Single(_refreshed);
        Assert.Equal(1, await _db.Jobs.CountAsync(Cancellation));
    }

    [Fact]
    public async Task EntireCohortIsConfirmedOnceAcrossPagesAndARefreshFailureCannotRepeatIt()
    {
        var scope = await Seed(24, true);
        var handler = Handler();
        var firstPage = await handler.PreviewAsync(scope, 20, 0, Cancellation);
        _fixture.Now = _fixture.Now.AddSeconds(15);
        var page = await handler.PreviewAsync(scope, 20, 20, Cancellation, firstPage.Fingerprint);
        Assert.Equal(firstPage.Fingerprint, page.Fingerprint);
        Assert.Equal(firstPage.ExpiresAtUtc, page.ExpiresAtUtc);
        Assert.Equal(4, page.Rows.Count);
        Assert.Equal(24, page.Eligible);
        Assert.Equal(24, page.Reviews);
        Assert.Equal(24, page.ReviewEmails);
        Assert.Equal(0, page.ScoreEmails);
        Assert.True(page.ImplicitReview);
        var request = Guid.NewGuid();
        Task<PublicationConfirmation> Confirm() => handler.PublishAsync(scope, request, page.Fingerprint, Cancellation);
        _allowReview = false;
        await ErrorCode("FORBIDDEN", Confirm);
        _allowReview = true;
        _failRefresh = true;
        var first = await Confirm();
        Assert.Equal(new PublicationConfirmation(24, 24, 24, false, true), first);
        Assert.Equal(24, _refreshed.Distinct().Count());
        _fixture.Now = _fixture.Now.AddMinutes(6);
        Assert.True((await Confirm()).Replayed);
        _allowReview = false;
        await ErrorCode("FORBIDDEN", Confirm);
        _allowReview = true;
        await ErrorCode("CONFLICT", () => Handler("other").PublishAsync(scope, request, page.Fingerprint, Cancellation));
        var after = await handler.PreviewAsync(scope, 20, 0, Cancellation);
        Assert.Equal(24, after.AlreadyReleased);
        Assert.Equal(0, after.Eligible);
        await ErrorCode("CONFLICT", () => handler.PublishAsync(scope, request, after.Fingerprint, Cancellation));
        var noop = await handler.PublishAsync(scope, Guid.NewGuid(), after.Fingerprint, Cancellation);
        Assert.Equal(0, noop.Notifications);
        Assert.Equal(24, _refreshed.Count);
        Assert.Equal(24, await _db.ResultDeliveryIntents.CountAsync(Cancellation));
        Assert.Equal(24, await _db.AuditEvents.CountAsync(e => e.Type == "RefTestPublished", Cancellation));
        Assert.Equal(2, await _db.PublicationReceipts.CountAsync(Cancellation));
        Assert.True((await _db.ExamSessions.SingleAsync(Cancellation)).AnswerKeyExposed);
    }

    [Fact]
    public async Task ChangedActorExpiredReviewAndLateCompletionRequireFreshConfirmation()
    {
        var scope = await Seed(2, leaveLastPending: true);
        var handler = Handler();
        var page = await handler.PreviewAsync(scope, 20, 0, Cancellation);
        Assert.Equal(1, page.Eligible);
        Assert.Equal(1, page.Blocked);
        await ErrorCode("STALE", () => Handler("other").PublishAsync(scope, Guid.NewGuid(), page.Fingerprint, Cancellation));
        _fixture.Now = _fixture.Now.AddMinutes(5);
        await ErrorCode("STALE", () => handler.PublishAsync(scope, Guid.NewGuid(), page.Fingerprint, Cancellation));
        var current = await handler.PreviewAsync(scope, 20, 0, Cancellation);
        var late = await _db.RefTests.SingleAsync(t => t.Status == RefTestStatus.InProgress, Cancellation);
        late.Complete(0, 0, 1, 0, [], ["q"], [], now: late.StartedAt!.Value.AddMinutes(3));
        (await _db.ExamSessions.SingleAsync(Cancellation)).TouchPublication(Now);
        await _db.SaveChangesAsync(Cancellation);
        await ErrorCode("STALE", () => handler.PublishAsync(scope, Guid.NewGuid(), current.Fingerprint, Cancellation));
        await ErrorCode("STALE", () => handler.PreviewAsync(scope, 1, 1, Cancellation, current.Fingerprint));
        Assert.False(await _db.PublicationReceipts.AnyAsync(Cancellation));
        Assert.Empty(_refreshed);
        Assert.Equal(2, (await handler.PreviewAsync(scope, 20, 0, Cancellation)).Eligible);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ConcurrentConfirmationsPublishOnceAndOnlyTheSameRequestReplays(bool identical)
    {
        var scope = await Seed();
        var handler = Handler();
        var page = await handler.PreviewAsync(scope, 20, 0, Cancellation);
        var request = Guid.NewGuid();
        Task<PublicationConfirmation> Confirm() => handler.PublishAsync(scope, request, page.Fingerprint, Cancellation);
        _fixture.BeforeSave = async () =>
        {
            var winner = await handler.PublishAsync(scope, identical ? request : Guid.NewGuid(), page.Fingerprint, Cancellation);
            Assert.False(winner.Replayed);
            Assert.Equal(1, winner.ScoresReleased);
        };
        if (identical)
            Assert.True((await Confirm()).Replayed);
        else
            await ErrorCode("STALE", Confirm);
        Assert.Single(_refreshed);
        Assert.Single(await _db.PublicationReceipts.ToListAsync(Cancellation));
        Assert.Single(await _db.ResultDeliveryIntents.ToListAsync(Cancellation));
        Assert.Single(await _db.AuditEvents.Where(e => e.Type == "RefTestPublished").ToListAsync(Cancellation));
    }

    [Fact]
    public async Task ExclusionDuringConfirmationInvalidatesTheWholeCohortAndHidesTheExcludedIdentity()
    {
        var scope = await Seed(2);
        var handler = Handler();
        var page = await handler.PreviewAsync(scope, 20, 0, Cancellation);
        Assert.Equal(2, page.Eligible);
        _fixture.BeforeSave = async () =>
        {
            var session = await _db.ExamSessions.SingleAsync(Cancellation);
            var entry = await _db.ExamSessionEntries.OrderBy(e => e.Position).FirstAsync(Cancellation);
            entry.Exclude(ExamEntryDisposition.Withdrawn, Now);
            (await _db.RefTests.SingleAsync(t => t.ExamSessionEntryId == entry.Id, Cancellation)).Anonymize(Now);
            session.TouchPublication(Now);
            await _db.SaveChangesAsync(Cancellation);
        };
        await ErrorCode("STALE", () => handler.PublishAsync(scope, Guid.NewGuid(), page.Fingerprint, Cancellation));
        var fresh = await handler.PreviewAsync(scope, 20, 0, Cancellation);
        Assert.Equal(1, fresh.Excluded);
        Assert.Equal(1, fresh.Eligible);
        Assert.Single(fresh.Rows);
        Assert.Empty(_refreshed);
        Assert.False(await _db.RefTests.AnyAsync(t => t.ScorePublishedAtUtc != null, Cancellation));
        Assert.False(await _db.PublicationReceipts.AnyAsync(Cancellation));
    }

    [Fact]
    public async Task WinnerBetweenReceiptLookupAndCohortReadReturnsTheOriginalReceipt()
    {
        var scope = await Seed();
        var winner = Handler();
        var page = await winner.PreviewAsync(scope, 20, 0, Cancellation);
        var request = Guid.NewGuid();
        var delayed = Handler(beforeLoad: () => winner.PublishAsync(scope, request, page.Fingerprint, Cancellation));
        var reply = await delayed.PublishAsync(scope, request, page.Fingerprint, Cancellation);
        Assert.True(reply.Replayed);
        Assert.Equal(1, reply.ScoresReleased);
        Assert.Single(_refreshed);
        Assert.Single(await _db.PublicationReceipts.ToListAsync(Cancellation));
    }

    private sealed class InterleavedRead(IPublicationUnitOfWork work, Func<Task> beforeLoad) : IPublicationUnitOfWork
    {
        public IRefTestUnitOfWork RefTests => work.RefTests;
        public ValueTask DisposeAsync() => work.DisposeAsync();
        public Task<PublicationReceipt?> FindReceiptAsync(Guid id, CancellationToken ct) => work.FindReceiptAsync(id, ct);
        public async Task<PublicationTarget?> LoadAsync(Guid id, bool inSession, CancellationToken ct)
        {
            await beforeLoad();
            return await work.LoadAsync(id, inSession, ct);
        }
        public void RecordReceipt(PublicationReceipt receipt) => work.RecordReceipt(receipt);
        public void RecordClose(SessionPublicationCycle cycle) => work.RecordClose(cycle);
        public Task CommitAsync(CancellationToken ct) => work.CommitAsync(ct);
    }

    [Fact]
    public async Task SaveFailureRollsBackEveryReleaseAndTheReceipt()
    {
        var scope = await Seed(3);
        var handler = Handler();
        var page = await handler.PreviewAsync(scope, 20, 0, Cancellation);
        _fixture.BeforeSave = () => throw new InvalidOperationException("Simulated interruption.");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            handler.PublishAsync(scope, Guid.NewGuid(), page.Fingerprint, Cancellation));
        Assert.Empty(_refreshed);
        Assert.False(await _db.RefTests.AnyAsync(t => t.ScorePublishedAtUtc != null, Cancellation));
        Assert.False(await _db.PublicationReceipts.AnyAsync(Cancellation));
        Assert.False(await _db.ResultDeliveryIntents.AnyAsync(Cancellation));
        Assert.False(await _db.AuditEvents.AnyAsync(e => e.Type == "RefTestPublished", Cancellation));
    }
}
