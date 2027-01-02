using System.Reflection;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTests.Events;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>Reset and revive use cases, with SQLite for the linked legacy policy lookup.</summary>
public sealed class RefTestResetHandlerTests
{
    private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ResetClearsStartAuthorityEvenWithTheSameInvitation(bool hard, bool regenerate)
    {
        var attempt = Completed();
        Assert.Throws<RefTestValidationException>(() => attempt.AcceptPrivacyNotice("other", Now));
        Assert.Equal("v1", attempt.PrivacyNoticeVersion);
        if (hard) attempt.HardReset(Now);
        else attempt.SoftReset(regenerate);

        Assert.Null(attempt.PrivacyNoticeAcceptedAt);
        Assert.Null(attempt.PrivacyNoticeVersion);
        Assert.Throws<RefTestValidationException>(() => attempt.Start("v1", Now));
    }

    [Fact]
    public void RevivalRequiresANewConfirmation()
    {
        var attempt = RefTest.Create(Guid.NewGuid(), "Synthetic", "Attempt", "test@example.invalid", 1, 15,
            ["q1"], false, false, now: Now.AddDays(-10));
        attempt.AcceptPrivacyNotice("v1", Now.AddDays(-9));
        attempt.Expire(Now.AddDays(-1));
        attempt.Revive(Now);
        Assert.Null(attempt.PrivacyNoticeAcceptedAt);
        Assert.Null(attempt.PrivacyNoticeVersion);
        Assert.Throws<RefTestValidationException>(() => attempt.Start("v1", Now));
    }

    private static RefTestSchedule ClosedWindow =>
        new(InvitationMode.Disabled, null, Now.AddHours(-2), Now, "UTC");

    private static RefTestScheduleRequest Replacement =>
        new(InvitationMode.Disabled, "UTC", Validity: TimeSpan.FromDays(2));

    private static readonly ScoringPolicy OriginalPolicy = RefTestScoringPolicy.Confirm(new() { PassingPercentage = 50 }, Now.AddHours(-2));

    private static RefTest Completed(bool invitationSent = true, DateTime? legacyOpening = null,
        RefTestSchedule? schedule = null, bool legacyScoring = false)
    {
        var refTest = RefTest.Create(Guid.NewGuid(), "Ada", "Lovelace", $"{Guid.NewGuid():N}@example.org", 2, 30,
            ["q1", "q2"], sendInvitationAutomatically: false, sendResultsAutomatically: false,
            scheduledAt: legacyOpening, now: Now.AddHours(-2), schedule: schedule,
            scoringPolicy: legacyScoring ? null : OriginalPolicy);
        if (invitationSent)
            refTest.SendInvitation(Now.AddHours(-2));
        refTest.AcceptPrivacyNotice("v1", Now.AddHours(-1));
        refTest.Start("v1", Now.AddHours(-1));
        refTest.Complete(1, 1, 2, 50, ["a1"], [], [], now: Now.AddMinutes(-40));
        return refTest;
    }

    private static RefTest Expired(bool invitationSent = true, RefTestSchedule? schedule = null)
    {
        var refTest = RefTest.Create(Guid.NewGuid(), "Ada", "Lovelace", $"{Guid.NewGuid():N}@example.org", 2, 30,
            ["q1", "q2"], sendInvitationAutomatically: false, sendResultsAutomatically: false,
            now: Now.AddDays(-10), schedule: schedule, scoringPolicy: OriginalPolicy);
        if (invitationSent)
            refTest.SendInvitation(Now.AddDays(-10));
        refTest.Expire(schedule?.StartBeforeUtc ?? Now.AddDays(-3));
        return refTest;
    }

    private static (IRefTestSubscriptionService, EventCounter) Events() => EventCounter.Create();

    [Theory]
    [InlineData(RefTestResetType.Soft, false, SettingId.FeatureSoftReset)]
    [InlineData(RefTestResetType.Hard, false, SettingId.FeatureHardReset)]
    [InlineData(RefTestResetType.Soft, true, SettingId.FeatureRotateLink)]
    [InlineData(RefTestResetType.Soft, true, SettingId.FeatureRequestInvitations)]
    [InlineData(RefTestResetType.Hard, false, SettingId.FeatureDispatchInvitations)]
    [InlineData(RefTestResetType.Hard, false, SettingId.FeatureBulkActions)]
    public async Task Denied_reset_keeps_all_results_tokens_and_jobs(RefTestResetType mode, bool rotate, SettingId denied)
    {
        var first = Completed(invitationSent: false);
        var second = Completed();
        var token = second.Token;
        var unit = new FakeUnitOfWork(first, second);
        var (events, counter) = Events();
        var handler = new ResetRefTestsHandler(events, new FixedTime(Now), FeatureSelection.Defaults.With(denied, false));
        var error = await Assert.ThrowsAsync<SettingsValidationException>(() => handler.HandleAsync(
            [first.Id, second.Id], mode, rotate, unit, TestContext.Current.CancellationToken,
            findPending: (_, _) => Task.FromResult<(InvitationIntent, DateTime)?>(null)));
        Assert.Equal(FeatureAccess.Disabled, error.Code);
        Assert.Equal(denied, error.Id);
        Assert.Empty(unit.Log);
        Assert.Empty(unit.Invitations);
        Assert.Equal(RefTestStatus.Completed, first.Status);
        Assert.NotNull(first.CompletionId);
        Assert.Equal(token, second.Token);
        Assert.Equal(0, counter.Count);
    }

    [Theory]
    [InlineData(SettingId.FeatureRevive)]
    [InlineData(SettingId.FeatureMoveAttemptWindow)]
    [InlineData(SettingId.FeatureNewAutoInvitations)]
    [InlineData(SettingId.FeatureChangeNotifications)]
    [InlineData(SettingId.FeatureDispatchInvitations)]
    public async Task Revival_rechecks_replacement_and_delivery_before_rotation(SettingId denied)
    {
        var expired = Expired(schedule: ClosedWindow);
        var token = expired.Token;
        var unit = new FakeUnitOfWork(expired);
        var (events, counter) = Events();
        var handler = new ReviveRefTestsHandler(events, new FixedTime(Now), FeatureSelection.Defaults.With(denied, false));
        var error = await Assert.ThrowsAsync<SettingsValidationException>(() => handler.HandleAsync([expired.Id], unit,
            TestContext.Current.CancellationToken, Replacement with { Mode = InvitationMode.AsSoonAsEligible },
            expired.Version, canReschedule: true));
        Assert.Equal(denied, error.Id);
        Assert.Equal(token, expired.Token);
        Assert.Empty(unit.Log);
        Assert.Equal(0, counter.Count);
    }

    [Fact]
    public async Task Paused_dispatch_preserves_a_pending_invitation_before_a_hard_reset()
    {
        var attempt = Completed(invitationSent: false);
        var unit = new FakeUnitOfWork(attempt);
        var (events, _) = Events();
        var handler = new ResetRefTestsHandler(events, new FixedTime(Now),
            FeatureSelection.Defaults.With(SettingId.FeatureDispatchInvitations, false));
        var error = await Assert.ThrowsAsync<SettingsValidationException>(() => handler.HandleAsync(
            [attempt.Id], RefTestResetType.Hard, false, unit, TestContext.Current.CancellationToken,
            findPending: (_, _) => Task.FromResult<(InvitationIntent, DateTime)?>((InvitationIntent.Manual, Now))));
        Assert.Equal(FeatureAccess.Disabled, error.Code);
        Assert.Empty(unit.Log);
    }

    [Theory]
    [InlineData(RefTestResetType.Soft)]
    [InlineData(RefTestResetType.Hard)]
    public async Task ResetsClearOnlyTheGradeAndAdoptDefaultsOnlyForLegacyCompletions(RefTestResetType mode)
    {
        var known = Completed();
        var legacy = Completed(legacyScoring: true);
        Assert.True(known.Passed);
        Assert.NotNull(known.CompletionId);
        Assert.Null(legacy.Passed);
        var (events, _) = Events();
        var result = await new ResetRefTestsHandler(events, new FixedTime(Now), FeatureSelection.Defaults, defaults: new() { PassingPercentage = 90 })
            .HandleAsync([known.Id, legacy.Id], mode, false, new FakeUnitOfWork(known, legacy),
                TestContext.Current.CancellationToken);

        Assert.Empty(result.Failures);
        Assert.Equal(2, result.Reset.Count);
        Assert.All(result.Reset, item =>
        {
            Assert.Null(item.RefTest.Passed);
            Assert.Null(item.RefTest.CompletionId);
            Assert.Null(item.RefTest.Percentage);
            Assert.Null(item.RefTest.AnswerScore);
            Assert.Null(item.RefTest.AnswerTotal);
            Assert.Null(item.RefTest.QuestionScore);
        });
        Assert.Same(OriginalPolicy, known.ScoringPolicy);
        Assert.Empty(known.DomainEvents.OfType<ScoringPolicyAdoptedEvent>());
        Assert.Equal(90, legacy.ScoringPolicy!.Rules.PassingPercentage);
        Assert.Equal(Now, legacy.ScoringPolicy.FrozenAtUtc);
        Assert.Equal(legacy.ScoringPolicy, Assert.Single(legacy.DomainEvents.OfType<ScoringPolicyAdoptedEvent>()).Policy);
    }

    [Fact]
    public async Task UnavailableStandaloneDefaultsPreserveTheOriginalCompletionAndJobs()
    {
        var legacy = Completed(legacyScoring: true);
        var token = legacy.Token;
        var unit = new FakeUnitOfWork(legacy);
        var (events, counter) = Events();
        var result = await new ResetRefTestsHandler(events, new FixedTime(Now), FeatureSelection.Defaults)
            .HandleAsync([legacy.Id], RefTestResetType.Hard, true, unit, TestContext.Current.CancellationToken);
        Assert.IsType<ScoringException>(Assert.Single(result.Failures).Exception);
        Assert.Equal([$"discard:{legacy.Id}"], unit.Log);
        Assert.Equal(0, counter.Count);
        Assert.Equal(token, legacy.Token);
        Assert.Equal(50d, legacy.Percentage);
        Assert.Null(legacy.ScoringPolicy);
        Assert.Equal(RefTestStatus.Completed, legacy.Status);
    }

    [Fact]
    public async Task LinkedLegacyResetRequiresTheSessionPolicyAndAuditsItOnlyOnSuccess()
    {
        var ct = TestContext.Current.CancellationToken;
        using var fixture = new ExamSessionFixture();
        await using var db = fixture.CreateDbContext();
        var title = RefTestTitle.Create("Reset");
        var session = ExamSession.Create(Guid.NewGuid(), "Legacy", title.Id,
            new ExamSessionSettings(1, 30, ExamQuestionSelection.SharedRandom, [], ["q"], false, false, null), Now);
        var entry = session.AddEntry(session.CreationRequestId, Guid.NewGuid(), 1, Now);
        var attempt = RefTest.Create(title.Id, "Synthetic", "Fixture", "fixture@example.invalid", 1, 30,
            ["q"], false, false, now: Now);
        entry.LinkAttempt(attempt, Now);
        var receipt = session.ConfirmSubmission(session.CreationRequestId, ExamSessionOperation.Create, [entry], Now);
        session.LockRoster(Now);
        attempt.AcceptPrivacyNotice("v1", Now);
        attempt.Start("v1", Now);
        attempt.Complete(0, 0, 1, 0, [], ["q"], [], now: Now.AddMinutes(2));
        db.AddRange(title, session, entry, receipt, attempt);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();

        var protection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        var jobs = new JobEnqueueService(db, protection, NullLogger<JobEnqueueService>.Instance);
        var unit = new EfRefTestUnitOfWork(db, jobs);
        var (events, counter) = Events();
        var handler = new ResetRefTestsHandler(events, new FixedTime(Now.AddHours(1)), FeatureSelection.Defaults, defaults: new() { PassingPercentage = 90 });
        Task<ResetRefTestsOutcome> ResetAsync() => handler.HandleAsync([attempt.Id], RefTestResetType.Soft, false,
            unit, ct, findSessionPolicy: unit.GetSessionScoringPolicyAsync);

        var denied = await ResetAsync();
        Assert.IsType<ScoringException>(Assert.Single(denied.Failures).Exception);
        Assert.Equal(0d, (await db.RefTests.AsNoTracking().SingleAsync(ct)).Percentage);
        Assert.False(await db.AuditEvents.AnyAsync(e => e.Type == "ScoringPolicyAdopted", ct));

        var inherited = RefTestScoringPolicy.Adopt(new() { PassingPercentage = 65 }, Now.AddMinutes(30));
        (await db.ExamSessions.SingleAsync(ct)).AdoptScoringPolicy(inherited);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        Assert.Empty((await ResetAsync()).Failures);
        var saved = await db.RefTests.AsNoTracking().SingleAsync(ct);
        Assert.Equal(inherited, saved.ScoringPolicy);
        Assert.Equal(RefTestStatus.Pending, saved.Status);
        Assert.Null(saved.Percentage);
        Assert.Equal(1, counter.Count);
        Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.Type == "ScoringPolicyAdopted", ct));
    }

    [Fact]
    public async Task HardResetCancelsAllJobsReinvitesAndSavesPerItem()
    {
        var first = Completed();
        var second = Completed(invitationSent: false);
        var unitOfWork = new FakeUnitOfWork(first, second);
        var (events, counter) = Events();

        var outcome = await new ResetRefTestsHandler(events, new FixedTime(Now), FeatureSelection.Defaults)
            .HandleAsync([first.Id, second.Id], RefTestResetType.Hard, regenerateToken: false, unitOfWork, CancellationToken.None);

        Assert.Empty(outcome.Failures);
        Assert.All(outcome.Reset, item => Assert.Equal(RefTestStatus.Completed, item.OldStatus));
        Assert.All(outcome.Reset, item => Assert.Equal(RefTestStatus.Pending, item.RefTest.Status));
        Assert.Equal(
            [$"cancel-all:{first.Id}", $"invitation:{first.Id}", "save", $"cancel-all:{second.Id}", "save"],
            unitOfWork.Log);
        Assert.Equal(2, counter.Count);
    }

    [Fact]
    public async Task SoftResetWithoutNewTokenKeepsTheInvitationAndOnlyCancelsResultEmails()
    {
        var refTest = Completed();
        var unitOfWork = new FakeUnitOfWork(refTest);
        var (events, _) = Events();

        var outcome = await new ResetRefTestsHandler(events, new FixedTime(Now), FeatureSelection.Defaults)
            .HandleAsync([refTest.Id], RefTestResetType.Soft, regenerateToken: false, unitOfWork, CancellationToken.None);

        Assert.Single(outcome.Reset);
        Assert.Equal([$"cancel-results:{refTest.Id}", "save"], unitOfWork.Log);
    }

    [Fact]
    public async Task AFailedItemIsRolledBackAndTheBatchContinues()
    {
        var failing = Completed();
        var fine = Completed(invitationSent: false);
        var unitOfWork = new FakeUnitOfWork(failing, fine) { FailInvitationFor = failing.Id };
        var (events, counter) = Events();

        var outcome = await new ResetRefTestsHandler(events, new FixedTime(Now), FeatureSelection.Defaults)
            .HandleAsync([failing.Id, fine.Id], RefTestResetType.Hard, regenerateToken: false, unitOfWork, CancellationToken.None);

        Assert.Equal(fine, Assert.Single(outcome.Reset).RefTest);
        Assert.Equal(failing.Id, Assert.Single(outcome.Failures).RefTestId);
        Assert.Contains($"discard:{failing.Id}", unitOfWork.Log);
        Assert.Equal(1, unitOfWork.Log.Count(entry => entry == "save"));
        Assert.Equal(1, counter.Count);
    }

    [Fact]
    public async Task ReviveReinvitesExpiredTestsAndRejectsOthers()
    {
        var expired = Expired();
        var completed = Completed();
        var unknown = Guid.NewGuid();
        var unitOfWork = new FakeUnitOfWork(expired, completed);
        var (events, counter) = Events();

        var outcome = await new ReviveRefTestsHandler(events, new FixedTime(Now), FeatureSelection.Defaults)
            .HandleAsync([expired.Id, completed.Id, unknown], unitOfWork, CancellationToken.None);

        var revived = Assert.Single(outcome.Revived);
        Assert.Equal(RefTestStatus.Pending, revived.Status);
        Assert.Same(OriginalPolicy, revived.ScoringPolicy);
        Assert.Equal(Now, revived.CreatedAt);
        Assert.Collection(outcome.Failures,
            f => Assert.IsType<InvalidRefTestStatusException>(f.Exception),
            f => Assert.IsType<RefTestNotFoundException>(f.Exception));
        Assert.Contains($"invitation:{expired.Id}", unitOfWork.Log);
        Assert.Contains($"discard:{completed.Id}", unitOfWork.Log);
        Assert.Equal(1, counter.Count);
    }

    [Fact]
    public async Task LegacyScheduledSoftResetAtCutoffLeavesResultsTokenAndJobsAloneAndContinuesTheBatch()
    {
        var closed = Completed(legacyOpening: Now.AddHours(-1));
        var other = Completed();
        var token = closed.Token;
        var unit = new FakeUnitOfWork(closed, other);
        var (events, counter) = Events();
        var config = new RefTestExpirationConfiguration { ExpirationIfNotStarted = TimeSpan.FromHours(1) };
        var result = await new ResetRefTestsHandler(events, new FixedTime(Now), FeatureSelection.Defaults, config)
            .HandleAsync([closed.Id, other.Id], RefTestResetType.Soft, false, unit, TestContext.Current.CancellationToken);

        Assert.IsType<RefTestExpiredException>(Assert.Single(result.Failures).Exception);
        Assert.Equal(RefTestStatus.Completed, closed.Status);
        Assert.Equal(1, closed.QuestionScore);
        Assert.Equal(["a1"], closed.SelectedAnswerIds);
        Assert.Equal(Now.AddMinutes(-40), closed.CompletedAt);
        Assert.Equal(token, closed.Token);
        Assert.Null(closed.Schedule);
        Assert.Equal(other, Assert.Single(result.Reset).RefTest);
        Assert.Equal([$"discard:{closed.Id}", $"cancel-results:{other.Id}", "save"], unit.Log);
        Assert.Equal(1, counter.Count);
    }

    [Fact]
    public async Task HardResetFreezesLegacyDeadlineBeforeChangingCreationAnchor()
    {
        var test = Completed(legacyOpening: Now.AddHours(-1));
        var unit = new FakeUnitOfWork(test);
        var (events, _) = Events();
        var config = new RefTestExpirationConfiguration { ExpirationIfNotStarted = TimeSpan.FromHours(2) };
        var result = await new ResetRefTestsHandler(events, new FixedTime(Now), FeatureSelection.Defaults, config)
            .HandleAsync([test.Id], RefTestResetType.Hard, true, unit, TestContext.Current.CancellationToken);

        Assert.Empty(result.Failures);
        Assert.Equal(Now, test.CreatedAt);
        Assert.Equal(Now.AddHours(-1), test.ScheduledAt);
        Assert.Equal(Now.AddHours(1), test.StartBeforeUtc);
        Assert.Equal(InvitationIntent.Manual, Assert.Single(unit.Invitations).Intent);
        Assert.Empty(test.DomainEvents.OfType<RefTestScheduleChangedEvent>());
    }

    [Theory]
    [InlineData("forbidden", typeof(UnauthorizedAccessException))]
    [InlineData("missing-version", typeof(RefTestValidationException))]
    [InlineData("stale", typeof(RefTestScheduleConflictException))]
    [InlineData("invalid", typeof(RefTestValidationException))]
    [InlineData("bulk", typeof(RefTestValidationException))]
    [InlineData("open", typeof(RefTestValidationException))]
    [InlineData("missing-token", typeof(RefTestValidationException))]
    public async Task ARejectedReplacementCannotCancelJobsOrClearAnswers(string reason, Type failure)
    {
        var schedule = reason == "open"
            ? new RefTestSchedule(InvitationMode.Disabled, null, Now.AddHours(-2), Now.AddHours(1), "UTC")
            : ClosedWindow;
        var test = Completed(invitationSent: reason != "missing-token", schedule: schedule);
        var token = test.Token;
        var unit = new FakeUnitOfWork(test);
        var (events, counter) = Events();
        var request = reason switch
        {
            "invalid" => Replacement with { Validity = TimeSpan.Zero },
            "missing-token" => Replacement with { Mode = InvitationMode.AsSoonAsEligible },
            _ => Replacement
        };
        var result = await new ResetRefTestsHandler(events, new FixedTime(Now), FeatureSelection.Defaults)
            .HandleAsync(reason == "bulk" ? [test.Id, Guid.NewGuid()] : [test.Id], RefTestResetType.Soft,
                false, unit, TestContext.Current.CancellationToken, request,
                reason == "missing-version" ? null : test.Version + (reason == "stale" ? 1 : 0),
                canReschedule: reason != "forbidden");

        Assert.IsType(failure, result.Failures[0].Exception);
        Assert.Empty(result.Reset);
        Assert.Equal(RefTestStatus.Completed, test.Status);
        Assert.Equal(["a1"], test.SelectedAnswerIds);
        Assert.Equal(token, test.Token);
        Assert.Equal(schedule, test.Schedule);
        Assert.Equal([$"discard:{test.Id}"], unit.Log);
        Assert.Equal(0, counter.Count);
    }

    [Fact]
    public async Task AuthorizedSoftResetChangesTheClosedWindowAndPreservesTheDeliveredLink()
    {
        var test = Completed(schedule: ClosedWindow);
        var token = test.Token;
        var sent = test.InvitationSentAt;
        var unit = new FakeUnitOfWork(test);
        var (events, _) = Events();
        var result = await new ResetRefTestsHandler(events, new FixedTime(Now), FeatureSelection.Defaults)
            .HandleAsync([test.Id], RefTestResetType.Soft, false, unit, TestContext.Current.CancellationToken,
                Replacement, test.Version, canReschedule: true);

        Assert.Empty(result.Failures);
        Assert.Equal(token, test.Token);
        Assert.Equal(sent, test.InvitationSentAt);
        Assert.Equal(RefTestStatus.Pending, test.Status);
        Assert.Equal(Now.AddDays(2), test.StartBeforeUtc);
        Assert.Empty(unit.Invitations);
        var audit = Assert.Single(test.DomainEvents.OfType<RefTestScheduleChangedEvent>());
        Assert.Equal(ClosedWindow, audit.Previous);
        Assert.Equal(test.Schedule, audit.Current);
        Assert.Equal(2, audit.Revision);
        Assert.Equal(Now, audit.OccurredAt);
    }

    [Fact]
    public async Task ReviveRequiresAReplacementAtTheDeadlineAndUsesTheNewDispatch()
    {
        var test = Expired(schedule: ClosedWindow);
        var token = test.Token;
        var unit = new FakeUnitOfWork(test);
        var (events, counter) = Events();
        var handler = new ReviveRefTestsHandler(events, new FixedTime(Now), FeatureSelection.Defaults);
        var ct = TestContext.Current.CancellationToken;
        var invalid = await handler.HandleAsync([test.Id], unit, ct);
        Assert.IsType<RefTestExpiredException>(Assert.Single(invalid.Failures).Exception);
        Assert.Equal(RefTestStatus.Expired, test.Status);
        Assert.Equal(token, test.Token);
        Assert.Equal([$"discard:{test.Id}"], unit.Log);

        var request = Replacement with { Mode = InvitationMode.AtOpening, OpensAt = Now.AddDays(1) };
        var result = await handler.HandleAsync([test.Id], unit, ct, request, test.Version, canReschedule: true);
        Assert.Single(result.Revived);
        Assert.Equal(RefTestStatus.Pending, test.Status);
        Assert.NotEqual(token, test.Token);
        Assert.Equal(Now.AddDays(3), test.StartBeforeUtc);
        Assert.Equal(InvitationIntent.Manual, Assert.Single(unit.Invitations).Intent);
        Assert.Equal(Now.AddDays(1), unit.Invitations[0].Dispatch);
        Assert.Equal(1, counter.Count);
    }

    [Theory]
    [InlineData(InvitationIntent.Manual, 1)]
    [InlineData(InvitationIntent.Automatic, 0)]
    public async Task DisablingAutomationOnRevivePreservesOnlyExplicitPendingRequests(InvitationIntent intent, int expected)
    {
        var test = Expired(invitationSent: false, schedule: ClosedWindow);
        var unit = new FakeUnitOfWork(test);
        var (events, _) = Events();
        var result = await new ReviveRefTestsHandler(events, new FixedTime(Now), FeatureSelection.Defaults)
            .HandleAsync([test.Id], unit, TestContext.Current.CancellationToken, Replacement, test.Version,
                canReschedule: true, findPending: (_, _) =>
                    Task.FromResult<(InvitationIntent, DateTime)?>((intent, Now.AddDays(1))));

        Assert.Single(result.Revived);
        Assert.Equal(expected, unit.Invitations.Count);
        if (expected > 0)
        {
            Assert.Equal(InvitationIntent.Manual, unit.Invitations[0].Intent);
            Assert.Null(unit.Invitations[0].Dispatch);
        }
    }

    private sealed class FakeUnitOfWork(params RefTest[] stored) : IRefTestUnitOfWork
    {
        public List<string> Log { get; } = [];
        public List<(InvitationIntent Intent, DateTime? Dispatch)> Invitations { get; } = [];
        public Guid? FailInvitationFor { get; init; }

        public Task<IReadOnlyList<RefTest>> GetRefTestsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RefTest>>([.. stored.Where(refTest => ids.Contains(refTest.Id))]);

        public Task StageResultEmailAsync(ResultEmailPayload payload, DateTime? executeAfter, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<RefTest?> DiscardChangesAsync(RefTest refTest, CancellationToken cancellationToken)
        {
            Log.Add($"discard:{refTest.Id}");
            return Task.FromResult<RefTest?>(null);
        }

        public Task CancelPendingJobsAsync(Guid refTestId, CancellationToken cancellationToken)
        {
            Log.Add($"cancel-all:{refTestId}");
            return Task.CompletedTask;
        }

        public Task CancelPendingResultEmailsAsync(Guid refTestId, CancellationToken cancellationToken)
        {
            Log.Add($"cancel-results:{refTestId}");
            return Task.CompletedTask;
        }

        public Task StageInvitationEmailAsync(RefTest refTest, DateTime? executeAfter, CancellationToken cancellationToken,
            InvitationIntent intent = InvitationIntent.Automatic)
        {
            if (refTest.Id == FailInvitationFor)
                throw new InvalidOperationException("token protection failed");
            Invitations.Add((intent, executeAfter));
            Log.Add($"invitation:{refTest.Id}");
            return Task.CompletedTask;
        }

        public Task SaveChangesAsync(CancellationToken cancellationToken)
        {
            Log.Add("save");
            return Task.CompletedTask;
        }

        public void AddRefTests(IEnumerable<RefTest> refTests) => throw new NotSupportedException();

        public Task<RefTest?> RevertRefTestAsync(RefTest refTest, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task StageApprovalNotificationAsync(ApprovalNotificationEmailPayload payload, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task StageApprovalDecisionEmailAsync(ApprovalDecisionEmailPayload payload, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Action BeginJobStaging() => throw new NotSupportedException();
    }

    public class EventCounter : DispatchProxy
    {
        public int Count { get; private set; }

        public static (IRefTestSubscriptionService Service, EventCounter Counter) Create()
        {
            var service = DispatchProxy.Create<IRefTestSubscriptionService, EventCounter>();
            return (service, (EventCounter)(object)service);
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name is not (nameof(IRefTestSubscriptionService.PublishRefTestResetAsync)
                or nameof(IRefTestSubscriptionService.PublishRefTestRevivedAsync)))
                throw new NotSupportedException(targetMethod?.Name);
            Count++;
            return Task.CompletedTask;
        }
    }

    private sealed class FixedTime(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now);
    }
}
