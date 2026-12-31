using System.Reflection;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Lifecycle;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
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

public sealed class PublicationCompletionTests
{
    private static readonly DateTime Now = new(2031, 3, 5, 10, 0, 0, DateTimeKind.Utc);
    private static readonly EmailConfiguration Email = new() { ScheduledDelayMinutes = 15 };

    [Theory]
    [InlineData(PublicationMode.Immediate, PublicationMode.Immediate, PublicationContent.FullReview)]
    [InlineData(PublicationMode.Immediate, PublicationMode.Manual, PublicationContent.Score)]
    [InlineData(PublicationMode.Manual, PublicationMode.Manual, PublicationContent.None)]
    public async Task Completion_saves_one_bound_decision_and_only_the_owed_stage(
        PublicationMode score, PublicationMode review, PublicationContent content)
    {
        using var fixture = new ExamSessionFixture { Now = Now };
        await using var db = fixture.CreateDbContext();
        var attempt = await StartAsync(db, new(score, review));
        var work = Work(db, fixture);
        await Handler(fixture).HandleAsync(attempt, [], "en", RefTestCompletionSource.Participant, work, Cancellation);
        var repeated = await ApplyPublication.ApplyAsync(attempt, null, PublicationAction.Automatic, Now, Email, work, Cancellation);
        Assert.False(repeated.Changed);
        await work.SaveChangesAsync(Cancellation);

        await using var read = fixture.CreateDbContext();
        var stored = await read.RefTests.SingleAsync(Cancellation);
        Assert.Equal(content, stored.PublicationState?.Content);
        Assert.Equal(stored.CompletionId, stored.PublicationKey);
        Assert.NotNull(stored.Passed);
        Assert.Equal(content == PublicationContent.None ? 0 : 1,
            await read.AuditEvents.CountAsync(e => e.Type == "RefTestPublished", Cancellation));
        if (content == PublicationContent.None)
            Assert.False(await read.ResultDeliveryIntents.AnyAsync(Cancellation));
        else
        {
            var intent = await read.ResultDeliveryIntents.SingleAsync(Cancellation);
            Assert.Equal(content, intent.Content);
            Assert.Equal(stored.CompletionId, intent.CompletionKey);
            Assert.Equal(Now.AddMinutes(15), intent.DueAtUtc);
            Assert.True(intent.IsAutomatic);
        }

        foreach (var hard in new[] { false, true })
        {
            var copy = await read.RefTests.AsNoTracking().SingleAsync(Cancellation);
            void Reset()
            {
                if (hard)
                    copy.HardReset(Now);
                else
                    copy.SoftReset();
            }
            if (content == PublicationContent.None)
            {
                Reset();
                Assert.Null(copy.PublicationKey);
                Assert.Null(copy.CompletionId);
                Assert.Equal(stored.PublicationPolicy, copy.PublicationPolicy);
            }
            else
            {
                Assert.Throws<InvalidRefTestStatusException>(Reset);
                Assert.Equal(stored.PublicationState, copy.PublicationState);
                Assert.Equal(stored.Passed, copy.Passed);
            }
        }
    }

    [Theory]
    [InlineData(5, 15)]
    [InlineData(20, 20)]
    public async Task A_review_supersedes_an_unsent_score_without_restarting_its_delay(int releaseMinutes, int dueMinutes)
    {
        using var fixture = new ExamSessionFixture { Now = Now };
        await using var db = fixture.CreateDbContext();
        var attempt = await StartAsync(db, RefTestPublicationDefaults.Rules(false));
        var work = Work(db, fixture);
        await Handler(fixture).HandleAsync(attempt, [], "en", RefTestCompletionSource.ExpirationService, work, Cancellation);
        var decision = await ApplyPublication.ApplyAsync(attempt, null, PublicationAction.Review,
            Now.AddMinutes(releaseMinutes), Email, work, Cancellation);
        Assert.True(decision.ReviewReleased);
        Assert.False(decision.ScoreReleased);
        await work.SaveChangesAsync(Cancellation);

        await using var read = fixture.CreateDbContext();
        var intents = await read.ResultDeliveryIntents.ToListAsync(Cancellation);
        Assert.Equal(ResultDeliveryStatus.Superseded, intents.Single(i => i.Content == PublicationContent.Score).Status);
        var full = intents.Single(i => i.Content == PublicationContent.FullReview);
        Assert.Equal(ResultDeliveryStatus.Queued, full.Status);
        Assert.Equal(Now.AddMinutes(dueMinutes), full.DueAtUtc);
    }

    [Fact]
    public async Task Missing_policy_stops_before_grading_or_writing()
    {
        using var fixture = new ExamSessionFixture { Now = Now };
        await using var db = fixture.CreateDbContext();
        var attempt = await StartAsync(db, null);
        var error = await Assert.ThrowsAsync<PublicationException>(() => Handler(fixture, allowGrade: false)
            .HandleAsync(attempt, [], "en", RefTestCompletionSource.Participant, Work(db, fixture), Cancellation));
        Assert.Equal(PublicationError.Invalid, error.Error);
        Assert.Equal(RefTestStatus.InProgress, attempt.Status);
        Assert.False(db.ChangeTracker.HasChanges());
    }

    [Theory]
    [InlineData(PublicationMode.Immediate, PublicationMode.Manual, PublicationContent.Score)]
    [InlineData(PublicationMode.Immediate, PublicationMode.Immediate, PublicationContent.FullReview)]
    [InlineData(PublicationMode.Manual, PublicationMode.Manual, PublicationContent.None)]
    public async Task Settings_outage_preserves_submission_and_stages_only_owed_planning(
        PublicationMode score, PublicationMode review, PublicationContent content)
    {
        using var fixture = new ExamSessionFixture { Now = Now };
        await using var db = fixture.CreateDbContext();
        var attempt = await StartAsync(db, new(score, review));
        var unavailable = new CreationSettings(null);
        await Handler(fixture, settings: unavailable).HandleAsync(attempt, ["selected"], "en",
            RefTestCompletionSource.Participant, Work(db, fixture), Cancellation);

        await using var read = fixture.CreateDbContext();
        var saved = await read.RefTests.SingleAsync(Cancellation);
        Assert.Equal(RefTestStatus.Completed, saved.Status);
        Assert.Equal("selected", Assert.Single(saved.SelectedAnswerIds));
        Assert.True(saved.Passed);
        Assert.Equal(Now, saved.CompletedAt);
        Assert.Equal(content, saved.PublicationState?.Content);
        Assert.False(await read.ResultDeliveryIntents.AnyAsync(Cancellation));
        Assert.Equal(1, await read.AuditEvents.CountAsync(e => e.Type == "RefTestCompleted", Cancellation));
        if (content == PublicationContent.None)
            Assert.False(await read.Jobs.AnyAsync(Cancellation));
        else
        {
            Assert.Equal(1, unavailable.Reads);
            Assert.Equal(Now, saved.ScorePublishedAtUtc);
            SettingsDeliveryTests.AssertPlanningJob(await read.Jobs.SingleAsync(Cancellation), saved, content);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Failed_save_discards_grade_intent_and_audit_before_context_reuse(bool unavailable)
    {
        using var fixture = new ExamSessionFixture { Now = Now };
        await using var db = fixture.CreateDbContext();
        var attempt = await StartAsync(db, RefTestPublicationDefaults.Rules(false));
        var work = Work(db, fixture);
        fixture.BeforeSave = () => throw new InvalidOperationException("Injected failure.");
        await Assert.ThrowsAsync<InvalidOperationException>(() => Handler(fixture,
                settings: unavailable ? new CreationSettings(null) : null)
            .HandleAsync(attempt, [], "en", RefTestCompletionSource.Participant, work, Cancellation));
        Assert.Null(fixture.BeforeSave);
        Assert.False(db.ChangeTracker.HasChanges());
        db.RefTestTitles.Add(RefTestTitle.Create("Next operation"));
        await db.SaveChangesAsync(Cancellation);

        await using var read = fixture.CreateDbContext();
        var stored = await read.RefTests.SingleAsync(Cancellation);
        Assert.Equal(RefTestStatus.InProgress, stored.Status);
        Assert.Null(stored.PublicationKey);
        Assert.Null(stored.CompletionId);
        Assert.False(await read.Jobs.AnyAsync(Cancellation));
        Assert.False(await read.ResultDeliveryIntents.AnyAsync(Cancellation));
        Assert.False(await read.AuditEvents.AnyAsync(e => e.Type == "RefTestPublished" ||
            e.Type == "RefTestCompleted" || e.Type == "ResultDeliveryChanged", Cancellation));
    }

    [Fact]
    public async Task A_session_change_after_loading_the_guard_rolls_back_completion()
    {
        using var fixture = new ExamSessionFixture { Now = Now };
        var create = Create(1);
        await fixture.Handler().HandleAsync(create with { Setup = create.Setup with { SendAutomatedResults = true } }, Cancellation);
        await using var db = fixture.CreateDbContext();
        var attempt = await db.RefTests.SingleAsync(Cancellation);
        attempt.AcceptPrivacyNotice("v1", Now);
        attempt.Start("v1", Now);
        await db.SaveChangesAsync(Cancellation);
        var work = Work(db, fixture);
        await work.GetRefTestsAsync([attempt.Id], Cancellation);

        await using (var competing = fixture.CreateDbContext())
        {
            var session = await competing.ExamSessions.SingleAsync(Cancellation);
            session.TouchPublication(Now);
            await competing.SaveChangesAsync(Cancellation);
        }
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => Handler(fixture)
            .HandleAsync(attempt, [], "en", RefTestCompletionSource.Participant, work, Cancellation));
        Assert.False(db.ChangeTracker.HasChanges());
        await using var read = fixture.CreateDbContext();
        Assert.Equal(RefTestStatus.InProgress, (await read.RefTests.SingleAsync(Cancellation)).Status);
        Assert.False(await read.ResultDeliveryIntents.AnyAsync(Cancellation));
        Assert.False(await read.AuditEvents.AnyAsync(e => e.Type == "RefTestPublished", Cancellation));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task Participant_submission_retries_only_the_shared_guard_and_rechecks_the_timer(
        bool attemptChanged, bool deadlinePassed)
    {
        using var fixture = new ExamSessionFixture { Now = Now };
        var create = Create(2);
        await fixture.Handler().HandleAsync(create with { Setup = create.Setup with { SendAutomatedResults = true } }, Cancellation);
        var credentials = new RefTestSessionTokenService(new EphemeralDataProtectionProvider(), fixture);
        await using var seed = fixture.CreateDbContext();
        var roster = await seed.RefTests.ToListAsync(Cancellation);
        foreach (var member in roster)
        {
            member.AcceptPrivacyNotice("v1", Now);
            member.Start("v1", Now);
        }
        await seed.SaveChangesAsync(Cancellation);
        var inputs = roster.Select(member => new CompleteRefTestInput(credentials.Create(member), [], "en")).ToArray();

        var grades = 0;
        var questions = DispatchProxy.Create<IIhfRulesQuestionsService, ServiceProxy>();
        ((ServiceProxy)(object)questions).Call = (method, _) =>
        {
            Assert.Equal(nameof(IIhfRulesQuestionsService.CalculateScoreAsync), method);
            grades++;
            return Task.FromResult(new ScoreCalculation(1, 1, 2, 2, 50, [], []));
        };
        var (subscriptions, published) = CompleteRefTestHandlerTests.Recorder.Create();
        async Task SubmitAsync(int index)
        {
            await using var db = fixture.CreateDbContext();
            await RefTestLifecycleMutations.CompleteRefTestAsync(inputs[index], db, questions, Jobs(db, fixture),
                Email, subscriptions, credentials, Cancellation, fixture, new(), fixture);
        }

        // The first participant has been graded and is about to write. Interleave another
        // commit deterministically before EF opens its transaction.
        fixture.BeforeSave = async () =>
        {
            if (attemptChanged)
            {
                roster[0].SaveProgress(0, [], "nl", Now);
                await seed.SaveChangesAsync(Cancellation);
                return;
            }
            await SubmitAsync(1);
            if (deadlinePassed)
                fixture.Now = Now.AddHours(1);
        };

        if (attemptChanged)
            await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => SubmitAsync(0));
        else if (deadlinePassed)
            await Assert.ThrowsAsync<InvalidRefTestStatusException>(() => SubmitAsync(0));
        else
            await SubmitAsync(0);

        var expected = attemptChanged ? 0 : deadlinePassed ? 1 : 2;
        Assert.Equal(attemptChanged ? 1 : 2, grades);
        Assert.Equal(expected, published.Count);
        await using var read = fixture.CreateDbContext();
        Assert.Equal(expected, await read.RefTests.CountAsync(t => t.Status == RefTestStatus.Completed, Cancellation));
        Assert.Equal(expected, await read.ResultDeliveryIntents.CountAsync(Cancellation));
        Assert.Equal(expected, await read.AuditEvents.CountAsync(e => e.Type == "RefTestPublished", Cancellation));
        Assert.Equal(expected, await read.AuditEvents.CountAsync(e => e.Type == "RefTestCompleted", Cancellation));
    }

    internal static async Task<RefTest> StartAsync(RefTestManagementContext db, PublicationRules? rules,
        string titleName = "Publication")
    {
        var title = RefTestTitle.Create(titleName);
        var attempt = RefTest.Create(title.Id, Participant.FirstName, Participant.LastName, Participant.Email,
            1, 30, ["q"], false, true, now: Now, scoringPolicy: RefTestScoringPolicy.Confirm(new(), Now));
        if (rules is not null)
            attempt.FreezePublication(new PublicationPolicy(rules, false, PublicationOrigin.Override, Now, 1));
        attempt.AcceptPrivacyNotice("v1", Now);
        attempt.Start("v1", Now);
        db.AddRange(title, attempt);
        await db.SaveChangesAsync(Cancellation);
        return attempt;
    }

    internal static EfRefTestUnitOfWork Work(RefTestManagementContext db, TimeProvider clock) =>
        new(db, Jobs(db, clock), clock);

    private static JobEnqueueService Jobs(RefTestManagementContext db, TimeProvider clock) =>
        new(db, new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider()),
            NullLogger<JobEnqueueService>.Instance, clock);

    internal static CompleteRefTestHandler Handler(TimeProvider clock, bool allowGrade = true,
        ISettingsReader? settings = null)
    {
        var questions = DispatchProxy.Create<IIhfRulesQuestionsService, ServiceProxy>();
        ((ServiceProxy)(object)questions).Call = (method, _) =>
        {
            Assert.True(allowGrade);
            Assert.Equal(nameof(IIhfRulesQuestionsService.CalculateScoreAsync), method);
            return Task.FromResult(new ScoreCalculation(1, 1, 1, 1, 100, [], []));
        };
        var (subscriptions, _) = CompleteRefTestHandlerTests.Recorder.Create();
        return new CompleteRefTestHandler(questions, subscriptions, Email, clock, settings: settings);
    }
}
