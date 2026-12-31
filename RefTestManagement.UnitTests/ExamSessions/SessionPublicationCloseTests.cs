using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.ExamSessions;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Handball.Belgium.RefTestManagement.Infrastructure.Queries;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionFixture;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class SessionPublicationCloseTests
{
    private static readonly DateTimeOffset Opening = new(2031, 2, 1, 8, 0, 0, TimeSpan.Zero);
    private static readonly EmailConfiguration Email = new() { ScheduledDelayMinutes = 10 };

    private static async Task<Guid> Seed(ExamSessionFixture fixture, int count = 1, bool send = false)
    {
        fixture.Now = Opening;
        var command = Create(count, ExamQuestionSelection.RandomPerParticipant);
        var receipt = await fixture.Handler(validity: TimeSpan.FromHours(1)).HandleAsync(command with
        {
            Setup = command.Setup with { SendAutomatedInvitations = false, SendAutomatedResults = send }
        }, Cancellation);
        return receipt.SessionId;
    }

    private static JobEnqueueService Jobs(ExamSessionFixture fixture, RefTestManagementContext context) =>
        new(context, new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider()),
            NullLogger<JobEnqueueService>.Instance, fixture);

    private static async Task<bool> Scan(ExamSessionFixture fixture, Guid id, long cycle = 1)
    {
        await using var db = fixture.CreateDbContext();
        var handler = new CloseExamSessionHandler(() => new EfPublicationUnitOfWork(fixture, Jobs(fixture, db)),
            Email, fixture, new());
        return await handler.HandleAsync(id, cycle, Cancellation);
    }

    [Fact]
    public async Task GraceAndUncommittedTimeoutOnPageTwoBlockReviewAndRestartCatchesUp()
    {
        using var fixture = new ExamSessionFixture();
        var id = await Seed(fixture, 21, true);
        await using var db = fixture.CreateDbContext();
        var session = await db.ExamSessions.SingleAsync(Cancellation);
        var attempts = await (from entry in db.ExamSessionEntries
                              join attempt in db.RefTests on entry.Id equals attempt.ExamSessionEntryId
                              orderby entry.Position select attempt).ToListAsync(Cancellation);
        var early = attempts[0];
        var late = attempts[20];
        var start = Opening.UtcDateTime;
        var lastStart = start.AddMinutes(75);
        late.ReplaceSchedule(new(InvitationMode.Disabled, null, start, lastStart, "UTC"));
        early.AcceptPrivacyNotice("v1", start);
        early.Start("v1", start);
        early.Complete(0, 0, 2, 0, [], early.QuestionIds, [], now: start.AddMinutes(10));
        var work = new EfRefTestUnitOfWork(db, Jobs(fixture, db));
        await ApplyPublication.ApplyAsync(early, session, PublicationAction.Automatic, start.AddMinutes(10), Email, work, Cancellation);
        late.AcceptPrivacyNotice("v1", start);
        late.Start("v1", lastStart.AddMinutes(-1));
        late.ExtendTime(10);
        session.LockRoster(start);
        session.TouchPublication(start);
        await db.SaveChangesAsync(Cancellation);

        fixture.Now = Opening.AddHours(1);
        Assert.False(await Scan(fixture, id));
        db.ChangeTracker.Clear();
        Assert.Equal(lastStart, (await db.ExamSessions.SingleAsync(Cancellation)).NextPublicationCheckUtc);
        Assert.Empty(await db.DuePublicationsAsync(lastStart.AddTicks(-1), Cancellation));
        Assert.Single(await db.DuePublicationsAsync(lastStart, Cancellation));
        foreach (var minute in new[] { 75, 114, 115, 145 })
        {
            fixture.Now = Opening.AddMinutes(minute);
            Assert.False(await Scan(fixture, id));
        }
        Assert.Null((await db.RefTests.SingleAsync(t => t.Id == early.Id, Cancellation)).ReviewPublishedAtUtc);

        db.ChangeTracker.Clear();
        var current = await db.ExamSessions.SingleAsync(Cancellation);
        var running = await db.RefTests.SingleAsync(t => t.Id == late.Id, Cancellation);
        var now = fixture.Now.UtcDateTime;
        running.Complete(0, 0, 2, 0, [], running.QuestionIds, [], source: RefTestCompletionSource.ExpirationService, now: now);
        await ApplyPublication.ApplyAsync(running, current, PublicationAction.Automatic, now, Email, work, Cancellation);
        current.TouchPublication(now);
        await db.SaveChangesAsync(Cancellation);
        fixture.Now = Opening.AddDays(1);
        Assert.True(await Scan(fixture, id));
        Assert.False(await Scan(fixture, id));
        db.ChangeTracker.Clear();
        Assert.Equal(2, await db.RefTests.CountAsync(t => t.ReviewPublishedAtUtc != null, Cancellation));
        Assert.Equal(2, await db.ResultDeliveryIntents.CountAsync(t => t.Content == PublicationContent.FullReview, Cancellation));
        Assert.True((await db.ExamSessions.SingleAsync(Cancellation)).AnswerKeyExposed);
        Assert.Single(await db.SessionPublicationCycles.ToListAsync(Cancellation));
        Assert.Single(await db.AuditEvents.Where(e => e.Type == "ExamSessionPublicationClosed").ToListAsync(Cancellation));
        Assert.Empty(await db.DuePublicationsAsync(fixture.Now.UtcDateTime, Cancellation));
    }

    [Fact]
    public async Task EmptySittingClosesOnceAtEqualityEvenWithTwoWorkers()
    {
        using var fixture = new ExamSessionFixture { FailDraw = 1 };
        var id = await Seed(fixture);
        await using var db = fixture.CreateDbContext();
        Assert.Empty(await db.RefTests.ToListAsync(Cancellation));
        fixture.Now = Opening.AddHours(1).AddTicks(-1);
        Assert.False(await Scan(fixture, id));
        fixture.Now = fixture.Now.AddTicks(1);
        fixture.BeforeSave = async () => Assert.True(await Scan(fixture, id));
        Assert.False(await Scan(fixture, id));
        Assert.Single(await db.SessionPublicationCycles.ToListAsync(Cancellation));
        Assert.Empty(await db.ResultDeliveryIntents.ToListAsync(Cancellation));
        Assert.Empty(await db.DuePublicationsAsync(fixture.Now.UtcDateTime, Cancellation));
    }

    [Fact]
    public async Task AnExtensionAndThenACompletionRacingDeferralEachForceAFreshDecision()
    {
        using var fixture = new ExamSessionFixture();
        var id = await Seed(fixture);
        await using var db = fixture.CreateDbContext();
        var session = await db.ExamSessions.SingleAsync(Cancellation);
        var attempt = await db.RefTests.SingleAsync(Cancellation);
        var start = Opening.AddMinutes(58).UtcDateTime;
        attempt.AcceptPrivacyNotice("v1", start);
        attempt.Start("v1", start);
        session.LockRoster(start);
        session.TouchPublication(start);
        await db.SaveChangesAsync(Cancellation);
        fixture.Now = Opening.AddHours(1);
        fixture.BeforeSave = async () =>
        {
            attempt.ExtendTime(10);
            session.TouchPublication(fixture.Now.UtcDateTime);
            await db.SaveChangesAsync(Cancellation);
        };
        Assert.False(await Scan(fixture, id));
        await db.Entry(session).ReloadAsync(Cancellation);
        Assert.Equal(fixture.Now.UtcDateTime.AddMinutes(1), session.NextPublicationCheckUtc);
        fixture.Now = fixture.Now.AddMinutes(1);
        fixture.BeforeSave = async () =>
        {
            var now = fixture.Now.UtcDateTime;
            attempt.Complete(0, 0, 2, 0, [], attempt.QuestionIds, [], now: now);
            await ApplyPublication.ApplyAsync(attempt, session, PublicationAction.Automatic, now, Email,
                new EfRefTestUnitOfWork(db, Jobs(fixture, db), fixture), Cancellation);
            session.TouchPublication(now);
            await db.SaveChangesAsync(Cancellation);
        };
        Assert.True(await Scan(fixture, id));
        db.ChangeTracker.Clear();
        Assert.Equal(PublicationContent.FullReview, (await db.RefTests.SingleAsync(Cancellation)).PublicationState!.Content);
        Assert.Single(await db.SessionPublicationCycles.ToListAsync(Cancellation));
    }

    [Fact]
    public async Task ConsentLossDuringCloseDiscardsTheLosingReviewItsDeliveryAndItsAudit()
    {
        using var fixture = new ExamSessionFixture();
        var id = await Seed(fixture, send: true);
        await using var db = fixture.CreateDbContext();
        var session = await db.ExamSessions.SingleAsync(Cancellation);
        var attempt = await db.RefTests.SingleAsync(Cancellation);
        var start = Opening.UtcDateTime;
        attempt.AcceptPrivacyNotice("v1", start);
        attempt.Start("v1", start);
        attempt.Complete(0, 0, 2, 0, [], attempt.QuestionIds, [], now: start.AddMinutes(2));
        attempt.ApplyPublication(new(attempt.CompletionId!.Value,
            new(start.AddMinutes(2), PublicationTrigger.Completion, 1)));
        session.LockRoster(start);
        await db.SaveChangesAsync(Cancellation);
        fixture.Now = Opening.AddHours(1);
        fixture.BeforeSave = async () =>
        {
            var now = fixture.Now.UtcDateTime;
            (await db.ExamSessionEntries.SingleAsync(Cancellation)).Exclude(ExamEntryDisposition.Withdrawn, now);
            attempt.Anonymize(now);
            session.TouchPublication(now);
            await db.SaveChangesAsync(Cancellation);
        };
        Assert.True(await Scan(fixture, id));
        db.ChangeTracker.Clear();
        Assert.False((await db.ExamSessions.SingleAsync(Cancellation)).AnswerKeyExposed);
        Assert.Null((await db.RefTests.SingleAsync(Cancellation)).ReviewPublishedAtUtc);
        Assert.Empty(await db.ResultDeliveryIntents.ToListAsync(Cancellation));
        Assert.Single(await db.AuditEvents.Where(e => e.Type == "RefTestPublished").ToListAsync(Cancellation));
        Assert.Single(await db.SessionPublicationCycles.ToListAsync(Cancellation));
    }

    [Fact]
    public async Task ConcurrentOverrideMovesTheDeadlineInEitherDirectionAndStaleWakeCannotCloseNextCycle()
    {
        using var fixture = new ExamSessionFixture();
        var id = await Seed(fixture);
        fixture.Now = Opening.AddHours(1);
        await using var db = fixture.CreateDbContext();
        async Task Edit(int minute)
        {
            db.ChangeTracker.Clear();
            var session = await db.ExamSessions.SingleAsync(Cancellation);
            var attempt = await db.RefTests.SingleAsync(Cancellation);
            attempt.ReplaceSchedule(new(InvitationMode.Disabled, null, Opening.UtcDateTime,
                Opening.UtcDateTime.AddMinutes(minute), "UTC"));
            session.TouchPublication(fixture.Now.UtcDateTime);
            await db.SaveChangesAsync(Cancellation);
        }
        fixture.BeforeSave = () => Edit(120);
        Assert.False(await Scan(fixture, id));
        db.ChangeTracker.Clear();
        Assert.Equal(Opening.UtcDateTime.AddHours(2), (await db.ExamSessions.SingleAsync(Cancellation)).NextPublicationCheckUtc);
        await Edit(75);
        fixture.Now = Opening.AddMinutes(75);
        Assert.True(await Scan(fixture, id));
        db.ChangeTracker.Clear();
        var session = await db.ExamSessions.SingleAsync(Cancellation);
        var prior = await db.SessionPublicationCycles.SingleAsync(Cancellation);
        session.ReopenPublication(prior, fixture.Now.UtcDateTime);
        await db.SaveChangesAsync(Cancellation);
        Assert.False(await Scan(fixture, id, 1));
        Assert.True(await Scan(fixture, id, 2));
        Assert.Equal(2, await db.SessionPublicationCycles.CountAsync(Cancellation));
    }
}
