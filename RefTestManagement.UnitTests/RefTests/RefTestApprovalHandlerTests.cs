using System.Reflection;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>Approve and reject use cases against an in-memory unit of work.</summary>
public sealed class RefTestApprovalHandlerTests
{
    private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task DecisionsStayAvailableWithoutOptionalCreatorNotices()
    {
        var accepted = PendingApproval("one@example.invalid", sendInvitations: true);
        var declined = PendingApproval("two@example.invalid");
        var work = new FakeUnitOfWork(accepted, declined);
        var (subscriptions, _) = SubscriptionCounter.Create();
        var clock = new FixedTime(Now);
        var approved = await new ApproveRefTestsHandler(subscriptions, clock, notify: false)
            .HandleAsync([accepted.Id], "Approver", work, TestContext.Current.CancellationToken);
        var rejected = await new RejectRefTestsHandler(subscriptions, clock, notify: false)
            .HandleAsync([declined.Id], "Fixture reason", "Approver", work, TestContext.Current.CancellationToken);
        Assert.Single(approved.Approved);
        Assert.Single(rejected.Rejected);
        Assert.Equal([$"invitation:{accepted.Id}"], work.Jobs);
        Assert.Equal(2, work.Saves);
    }

    private static RefTest PendingApproval(string email, bool sendInvitations = false, string creatorEmail = "creator@example.org") =>
        RefTest.Create(Guid.NewGuid(), "Ada", "Lovelace", email, 2, 30, ["q1", "q2"],
            sendInvitationAutomatically: sendInvitations, sendResultsAutomatically: false,
            requiresApproval: true, creatorName: "Creator", creatorEmail: creatorEmail, now: Now.AddDays(-1));

    private static (ApproveRefTestsHandler, SubscriptionCounter) Approver()
    {
        var (service, counter) = SubscriptionCounter.Create();
        return (new ApproveRefTestsHandler(service, new FixedTime(Now), notify: true), counter);
    }

    [Fact]
    public async Task EachApprovalChecksTheCurrentTimeAndPublishesItsOwnDecisionTimestamp()
    {
        var first = PendingApproval("first@example.invalid", sendInvitations: true);
        var closed = PendingApproval("later@example.invalid");
        closed.ReplaceSchedule(new RefTestSchedule(InvitationMode.Disabled, null, Now.AddHours(-1), Now.AddSeconds(1), "UTC"));
        var last = PendingApproval("last@example.invalid");
        var work = new FakeUnitOfWork(first, closed, last);
        var (subscriptions, events) = SubscriptionCounter.Create();
        var handler = new ApproveRefTestsHandler(subscriptions, new AdvancingClock(), notify: true);

        var result = await handler.HandleAsync([first.Id, closed.Id, last.Id], "Approver", work, TestContext.Current.CancellationToken);

        Assert.Equal([first, last], result.Approved);
        Assert.IsType<RefTestExpiredException>(Assert.Single(result.Failures).Exception);
        Assert.Equal(RefTestStatus.PendingApproval, closed.Status);
        Assert.Equal([Now, Now.AddSeconds(2)], events.ApprovedAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedDecisionStagingOrSaveDiscardsEveryUncommittedApproval(bool failStaging)
    {
        var first = PendingApproval("first@example.invalid", sendInvitations: true);
        var second = PendingApproval("second@example.invalid", sendInvitations: true);
        var work = new FakeUnitOfWork(first, second) { FailDecision = failStaging, FailSave = !failStaging };
        var (handler, publications) = Approver();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            handler.HandleAsync([first.Id, second.Id], "Approver", work, TestContext.Current.CancellationToken));

        Assert.Equal([first.Id, second.Id], work.Discarded);
        Assert.Empty(work.Jobs);
        Assert.Equal(0, publications.Count);
    }

    [Fact]
    public async Task ClosedApprovalFailsOnlyThatRowAndRequiresFreshApprovalAfterRescheduling()
    {
        var closed = PendingApproval("closed@example.invalid", sendInvitations: true);
        closed.ReplaceSchedule(new RefTestSchedule(InvitationMode.AsSoonAsEligible, null, Now.AddHours(-2), Now, "UTC"));
        var token = closed.Token;
        var created = closed.CreatedAt;
        var valid = PendingApproval("open@example.invalid");
        var work = new FakeUnitOfWork(closed, valid);
        var (handler, publications) = Approver();

        var batch = await handler.HandleAsync([closed.Id, valid.Id], "Approver", work, TestContext.Current.CancellationToken);

        Assert.Same(valid, Assert.Single(batch.Approved));
        Assert.IsType<RefTestExpiredException>(Assert.Single(batch.Failures).Exception);
        Assert.Equal(RefTestStatus.PendingApproval, closed.Status);
        Assert.Equal(token, closed.Token);
        Assert.Equal(created, closed.CreatedAt);
        Assert.Null(closed.ProtectedInvitationToken);
        Assert.Equal(["decision:creator@example.org:1:True"], work.Jobs);
        Assert.Equal(1, publications.Count);

        closed.ReplaceSchedule(new RefTestSchedule(InvitationMode.AtOpening, Now.AddDays(1),
            Now.AddDays(1), Now.AddDays(2), "UTC"));
        Assert.Equal(RefTestStatus.PendingApproval, closed.Status);
        Assert.Equal(token, closed.Token);
        var next = await handler.HandleAsync([closed.Id], "Approver", work, TestContext.Current.CancellationToken);
        Assert.Same(closed, Assert.Single(next.Approved));
        Assert.Equal(Now.AddDays(1), work.Dispatch);
        Assert.Equal(2, publications.Count);
    }

    [Theory]
    [InlineData(-1)]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ApprovalRespectsSeparateDispatchAndDoesNotMoveTheStoredWindow(int dispatchDay)
    {
        var attempt = PendingApproval("scheduled@example.invalid", sendInvitations: true);
        var schedule = new RefTestSchedule(InvitationMode.Scheduled, Now.AddDays(dispatchDay),
            Now.AddDays(2), Now.AddDays(9), "Europe/Brussels");
        attempt.ReplaceSchedule(schedule);
        var work = new FakeUnitOfWork(attempt);
        var (handler, _) = Approver();

        var outcome = await handler.HandleAsync([attempt.Id], "Approver", work, TestContext.Current.CancellationToken);

        Assert.Same(attempt, Assert.Single(outcome.Approved));
        Assert.Equal(Now.AddDays(Math.Max(dispatchDay, 0)), work.Dispatch);
        Assert.Equal(schedule, attempt.Schedule);
    }

    [Fact]
    public async Task LegacyScheduledApprovalFreezesTheOriginalCutoffBeforeChangingTheCreationAnchor()
    {
        RefTest Legacy(int? openingHours) =>
            RefTest.Create(Guid.NewGuid(), "Test", "Fixture", "legacy@example.invalid", 1, 30, ["q"], false, false,
                requiresApproval: true, scheduledAt: openingHours.HasValue ? Now.AddHours(openingHours.Value) : null,
                now: Now.AddDays(-4));
        var open = Legacy(-1);
        var closed = Legacy(-2);
        var unscheduled = Legacy(null);
        var work = new FakeUnitOfWork(open, closed, unscheduled);
        var (subscriptions, _) = SubscriptionCounter.Create();
        var handler = new ApproveRefTestsHandler(subscriptions, new FixedTime(Now),
            new RefTestExpirationConfiguration { ExpirationIfNotStarted = TimeSpan.FromHours(2) }, notify: true);

        var batch = await handler.HandleAsync([open.Id, closed.Id, unscheduled.Id],
            "Approver", work, TestContext.Current.CancellationToken);

        Assert.Equal([open, unscheduled], batch.Approved);
        Assert.Equal(closed.Id, Assert.Single(batch.Failures).RefTestId);
        Assert.Equal(RefTestStatus.PendingApproval, closed.Status);
        Assert.Null(closed.Schedule);
        Assert.Equal(Now, open.CreatedAt);
        Assert.Equal(Now.AddHours(1), open.StartBeforeUtc);
        Assert.Equal(Now, unscheduled.CreatedAt);
        Assert.Null(unscheduled.Schedule);
        Assert.Empty(work.Jobs);
    }

    [Fact]
    public async Task ApprovingStagesInvitationsAndOneDecisionEmailPerCreatorThenSavesOnce()
    {
        var withInvitation = PendingApproval("a@example.org", sendInvitations: true);
        var withoutInvitation = PendingApproval("b@example.org");
        var otherCreator = PendingApproval("c@example.org", creatorEmail: "other@example.org");
        var unitOfWork = new FakeUnitOfWork(withInvitation, withoutInvitation, otherCreator);
        var (handler, counter) = Approver();

        var outcome = await handler.HandleAsync(
            [withInvitation.Id, withoutInvitation.Id, otherCreator.Id], "Approver", unitOfWork, CancellationToken.None);

        Assert.Empty(outcome.Failures);
        Assert.All(outcome.Approved, refTest => Assert.Equal(RefTestStatus.Pending, refTest.Status));
        Assert.Equal(
            [$"invitation:{withInvitation.Id}", "decision:creator@example.org:2:True", "decision:other@example.org:1:True"],
            unitOfWork.Jobs);
        Assert.Equal(1, unitOfWork.Saves);
        Assert.Equal(3, counter.Count);
    }

    [Fact]
    public async Task AFailedInvitationUndoesThatApprovalOnly()
    {
        var failing = PendingApproval("fail@example.org", sendInvitations: true);
        var fine = PendingApproval("ok@example.org");
        var unitOfWork = new FakeUnitOfWork(failing, fine) { FailInvitationFor = failing.Id };
        var (handler, _) = Approver();

        var outcome = await handler.HandleAsync([failing.Id, fine.Id], "Approver", unitOfWork, CancellationToken.None);

        Assert.Equal(fine, Assert.Single(outcome.Approved));
        var failure = Assert.Single(outcome.Failures);
        Assert.Equal(failing.Id, failure.RefTestId);
        Assert.True(failure.DuringInvitation);
        Assert.Equal([failing.Id], unitOfWork.Reverted);
        Assert.DoesNotContain(unitOfWork.Jobs, job => job.StartsWith("invitation:"));
        Assert.Equal(1, unitOfWork.Saves);
    }

    [Fact]
    public async Task UnknownAndRepeatedIdsFailWithoutUndoingTheFirstApproval()
    {
        var refTest = PendingApproval("a@example.org");
        var unknown = Guid.NewGuid();
        var unitOfWork = new FakeUnitOfWork(refTest);
        var (handler, _) = Approver();

        var outcome = await handler.HandleAsync([refTest.Id, refTest.Id, unknown], "Approver", unitOfWork, CancellationToken.None);

        Assert.Equal(refTest, Assert.Single(outcome.Approved));
        Assert.Collection(outcome.Failures,
            f => Assert.IsType<InvalidOperationException>(f.Exception),
            f => Assert.IsType<RefTestNotFoundException>(f.Exception));
        Assert.Empty(unitOfWork.Reverted);
    }

    [Fact]
    public async Task NothingApprovedMeansNothingSaved()
    {
        var unitOfWork = new FakeUnitOfWork();
        var (handler, counter) = Approver();

        var outcome = await handler.HandleAsync([Guid.NewGuid()], "Approver", unitOfWork, CancellationToken.None);

        Assert.Empty(outcome.Approved);
        Assert.Equal(0, unitOfWork.Saves);
        Assert.Equal(0, counter.Count);
    }

    [Fact]
    public async Task RejectingStagesDecisionEmailsAndReportsInvalidOnes()
    {
        var pending = PendingApproval("a@example.org");
        var approved = PendingApproval("b@example.org");
        approved.Approve(Now);
        var unitOfWork = new FakeUnitOfWork(pending, approved);
        var (service, counter) = SubscriptionCounter.Create();

        var outcome = await new RejectRefTestsHandler(service, new FixedTime(Now), notify: true)
            .HandleAsync([pending.Id, approved.Id], "Not this season", "Approver", unitOfWork, CancellationToken.None);

        Assert.Equal(pending, Assert.Single(outcome.Rejected));
        Assert.Equal(RefTestStatus.Rejected, pending.Status);
        Assert.IsType<InvalidRefTestStatusException>(Assert.Single(outcome.Failures).Exception);
        Assert.Equal(["decision:creator@example.org:1:False"], unitOfWork.Jobs);
        Assert.Equal(1, unitOfWork.Saves);
        Assert.Equal(1, counter.Count);
    }

    private sealed class FakeUnitOfWork(params RefTest[] stored) : IRefTestUnitOfWork
    {
        public List<string> Jobs { get; } = [];
        public List<Guid> Reverted { get; } = [];
        public int Saves { get; private set; }
        public DateTime? Dispatch { get; private set; }
        public Guid? FailInvitationFor { get; init; }
        public bool FailDecision { get; init; }
        public bool FailSave { get; init; }
        public List<Guid> Discarded { get; } = [];

        public Task<IReadOnlyList<RefTest>> GetRefTestsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RefTest>>([.. stored.Where(refTest => ids.Contains(refTest.Id))]);

        public void AddRefTests(IEnumerable<RefTest> refTests) => throw new NotSupportedException();

        public Task<RefTest?> RevertRefTestAsync(RefTest refTest, CancellationToken cancellationToken)
        {
            Reverted.Add(refTest.Id);
            return Task.FromResult<RefTest?>(null);
        }

        public Task StageResultEmailAsync(ResultEmailPayload payload, DateTime? executeAfter, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task ClearPersonalDataExportRequestsAsync(string email, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<RefTest?> DiscardChangesAsync(RefTest refTest, CancellationToken cancellationToken)
        {
            Discarded.Add(refTest.Id);
            Jobs.Clear();
            return Task.FromResult<RefTest?>(null);
        }

        public Task CancelPendingJobsAsync(Guid refTestId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task CancelPendingResultEmailsAsync(Guid refTestId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task StageInvitationEmailAsync(RefTest refTest, DateTime? executeAfter, CancellationToken cancellationToken,
            InvitationIntent intent = InvitationIntent.Automatic)
        {
            Dispatch = executeAfter;
            Jobs.Add($"invitation:{refTest.Id}");
            if (refTest.Id == FailInvitationFor)
                throw new InvalidOperationException("token protection failed");
            return Task.CompletedTask;
        }

        public Task StageApprovalNotificationAsync(ApprovalNotificationEmailPayload payload, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task StageApprovalDecisionEmailAsync(ApprovalDecisionEmailPayload payload, CancellationToken cancellationToken)
        {
            Jobs.Add($"decision:{payload.CreatorEmail}:{payload.RefTests.Count}:{payload.IsApproved}");
            if (FailDecision)
                throw new InvalidOperationException("Staging failed");
            return Task.CompletedTask;
        }

        public Action BeginJobStaging()
        {
            var count = Jobs.Count;
            return () => Jobs.RemoveRange(count, Jobs.Count - count);
        }

        public Task SaveChangesAsync(CancellationToken cancellationToken)
        {
            if (FailSave)
                throw new InvalidOperationException("Save failed");
            Saves++;
            return Task.CompletedTask;
        }
    }

    public class SubscriptionCounter : DispatchProxy
    {
        public int Count { get; private set; }
        public List<DateTime> ApprovedAt { get; } = [];

        public static (IRefTestSubscriptionService Service, SubscriptionCounter Counter) Create()
        {
            var service = DispatchProxy.Create<IRefTestSubscriptionService, SubscriptionCounter>();
            return (service, (SubscriptionCounter)(object)service);
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name is not (nameof(IRefTestSubscriptionService.PublishRefTestApprovedAsync)
                or nameof(IRefTestSubscriptionService.PublishRefTestRejectedAsync)))
                throw new NotSupportedException(targetMethod?.Name);
            if (targetMethod.Name == nameof(IRefTestSubscriptionService.PublishRefTestApprovedAsync))
                ApprovedAt.Add((DateTime)args![3]!);
            Count++;
            return Task.CompletedTask;
        }
    }

    private sealed class AdvancingClock : TimeProvider
    {
        private int _seconds;
        public override DateTimeOffset GetUtcNow() => Now.AddSeconds(_seconds++);
    }

    private sealed class FixedTime(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now);
    }
}
