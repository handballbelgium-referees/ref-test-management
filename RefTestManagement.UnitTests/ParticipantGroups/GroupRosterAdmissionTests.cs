using System.Reflection;
using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using static Handball.Belgium.RefTestManagement.Application.Settings.SettingId;
using static Handball.Belgium.RefTestManagement.UnitTests.CreateRefTestsHandlerTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class GroupRosterAdmissionTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    internal static readonly SettingsValues Enabled = SettingsBaseline.Default.Values with
    {
        Features = FeatureSelection.Defaults.With(FeatureImportParticipantGroups, true)
    };
    internal static readonly ParticipantGroupAccess Creator = new(true, false, true, true, false);
    internal static GroupRosterBinding Bind(RosterRowReference row) =>
        new(row, new(Guid.NewGuid(), 2), new(Guid.NewGuid(), 1));

    // Keep staging distinct from persistence. A refusal at the final check must not
    // count as a committed save or publish a creation event.
    private sealed class GuardedWork : FakeUnitOfWork, IGroupRosterAdmission
    {
        private Func<CancellationToken, Task>? _reauthorize;
        public GroupRosterSelection? Prepared { get; private set; }
        public bool Stale { get; init; }
        public Action? BeforeCommit { get; init; }

        public Task PrepareGroupRosterAsync(GroupRosterSelection selection, Func<CancellationToken, Task> reauthorize,
            CancellationToken ct)
        {
            if (Stale) throw new GroupRosterException(GroupRosterException.Stale);
            Prepared = selection;
            _reauthorize = reauthorize;
            return Task.CompletedTask;
        }

        public override async Task SaveChangesAsync(CancellationToken cancellationToken)
        {
            BeforeCommit?.Invoke();
            if (_reauthorize != null) await _reauthorize(cancellationToken);
            await base.SaveChangesAsync(cancellationToken);
        }
    }

    [Theory]
    [InlineData("missing capability")]
    [InlineData("missing callback")]
    [InlineData("no view")]
    [InlineData("no creation")]
    [InlineData("approval required")]
    [InlineData("verification failed")]
    [InlineData("disabled")]
    [InlineData("stale")]
    public async Task RefusalsPrecedeTitleLookupDrawAndStaging(string cause)
    {
        var (subscriptions, events) = SubscriptionCounter.Create();
        var questions = new FakeQuestions();
        var work = cause == "missing capability" ? new FakeUnitOfWork() : new GuardedWork { Stale = cause == "stale" };
        var settings = cause == "disabled" ? SettingsBaseline.Default.Values : Enabled;
        Task<ParticipantGroupAccess> Authorize(CancellationToken _) => Task.FromResult(cause switch
        {
            "no view" => Creator with { View = false, Edit = true },
            "no creation" => Creator with { Create = false },
            "approval required" => Creator with { NeedsApproval = true },
            "verification failed" => throw new InvalidOperationException("Synthetic failure"),
            _ => Creator
        });
        var handler = new CreateRefTestsHandler(questions, subscriptions, TimeProvider.System,
            FeatureCreationTests.Reader(settings), authorizeGroups: cause == "missing callback" ? null : Authorize);
        var command = Command() with
        {
            TitleId = Guid.Empty, SpecificQuestionNumbers = ["1", "2"], GroupRoster = new([Bind(new(0))])
        };
        var error = await Assert.ThrowsAsync<GroupRosterException>(() => handler.HandleAsync(command, work, Ct,
            _ => throw new InvalidOperationException("Resolved title before admission")));
        Assert.Equal(cause == "stale" ? GroupRosterException.Stale : GroupRosterException.Unavailable, error.Code);
        Assert.Equal(error.Code, error.Message);
        Assert.Empty(error.Problems);
        Assert.Equal(0, questions.Lookups);
        Assert.Equal(0, questions.Draws);
        Assert.Empty(work.Added);
        Assert.Empty(work.Jobs);
        Assert.Equal(0, work.Saves);
        Assert.Equal(0, events.Created);
    }

    [Fact]
    public async Task ReviewChecksManualRowsAndDoesNotExposeConflictsWithoutAuthorization()
    {
        var work = new GuardedWork();
        var questions = new FakeQuestions();
        var access = Creator;
        var handler = new CreateRefTestsHandler(questions, SubscriptionCounter.Create().Service, TimeProvider.System,
            FeatureCreationTests.Reader(Enabled), authorizeGroups: _ => Task.FromResult(access));
        var manual = new RefTestParticipant("First", "Entry", "shared@example.invalid");
        var selected = manual with { FirstName = "Second" };
        var selection = new GroupRosterSelection([Bind(new(1))]);
        var command = Command(participants: [manual, selected]) with { GroupRoster = selection };
        var conflict = await Assert.ThrowsAsync<GroupRosterException>(() => handler.HandleAsync(command, work, Ct));
        Assert.Equal(GroupRosterException.ReviewRequired, conflict.Code);
        var problem = Assert.Single(conflict.Problems);
        Assert.Equal(RosterValidation.SharedMailbox, problem.Code);
        Assert.Equal([0, 1], problem.Positions.ToArray());

        var forged = command with
        {
            GroupRoster = new(selection.Bindings, [new(RosterValidation.SharedMailbox,
                [new(new(0), manual), new(new(1), selected with { FirstName = "Obsolete" })])])
        };
        var rejected = await Assert.ThrowsAsync<GroupRosterException>(() => handler.HandleAsync(forged, work, Ct));
        Assert.Contains(rejected.Problems, p => p.Code == RosterValidation.InvalidResolution);
        access = Creator with { View = false };
        var denied = await Assert.ThrowsAsync<GroupRosterException>(() => handler.HandleAsync(command, work, Ct));
        Assert.Equal(GroupRosterException.Unavailable, denied.Code);
        Assert.Empty(denied.Problems);
        Assert.Null(work.Prepared);
        Assert.Equal(0, questions.Draws);
        Assert.Empty(work.Added);
        Assert.Empty(work.Jobs);
    }

    [Theory]
    [InlineData("revoked")]
    [InlineData("approval revoked")]
    [InlineData("import paused")]
    [InlineData("batch paused")]
    [InlineData("notice paused")]
    [InlineData("defaults changed")]
    [InlineData("settings unavailable")]
    public async Task PendingWorkIsNotSavedOrPublishedAfterAChangedLiveDecision(string cause)
    {
        var (subscriptions, events) = SubscriptionCounter.Create();
        var access = Creator;
        var reader = new ExamSessionFixture.CreationSettings(Enabled);
        var handler = new CreateRefTestsHandler(new FakeQuestions(), subscriptions, TimeProvider.System, reader,
            authorizeGroups: _ => Task.FromResult(access));
        var command = Command(requiresApproval: cause == "notice paused") with { GroupRoster = new([Bind(new(1))]) };
        var work = new GuardedWork
        {
            BeforeCommit = () =>
            {
                switch (cause)
                {
                    case "revoked": access = Creator with { View = false }; break;
                    case "approval revoked": access = Creator with { NeedsApproval = true }; break;
                    case "settings unavailable": reader.Values = null; break;
                    case "defaults changed": reader.Values = Enabled with { ValiditySeconds = Enabled.ValiditySeconds + 1 }; break;
                    default:
                        var feature = cause switch
                        {
                            "notice paused" => FeatureNotifyApprovers,
                            "batch paused" => FeatureCreateBatch,
                            _ => FeatureImportParticipantGroups
                        };
                        reader.Values = Enabled with { Features = Enabled.Features.With(feature, false) };
                        break;
                }
            }
        };
        var denied = await Assert.ThrowsAsync<GroupRosterException>(() => handler.HandleAsync(command, work, Ct));
        Assert.Equal(GroupRosterException.Unavailable, denied.Code);
        Assert.Same(command.GroupRoster, work.Prepared);
        Assert.Equal(2, reader.Reads);
        Assert.Equal(0, work.Saves);
        Assert.Equal(0, events.Created);
    }

    [Fact]
    public async Task ConfirmedSharedMailboxFailureUsesItsOriginalOrdinalAndKeepsTheOtherPerson()
    {
        var (subscriptions, events) = SubscriptionCounter.Create();
        var handler = new CreateRefTestsHandler(new FakeQuestions(), subscriptions, TimeProvider.System,
            FeatureCreationTests.Reader(Enabled), authorizeGroups: _ => Task.FromResult(Creator));
        var first = new RefTestParticipant("First", "Entry", "shared@example.invalid");
        var next = first with { FirstName = "Second" };
        var selected = new GroupRosterSelection([Bind(new(1))],
            [new(RosterValidation.SharedMailbox, [new(new(0), first), new(new(1), next)])]);
        var command = Command(participants: [first, next]) with { GroupRoster = selected };
        var work = new GuardedWork { FailInvitationWhen = test => test.FirstName == next.FirstName };
        var result = await handler.HandleAsync(command, work, Ct);
        Assert.Same(selected, work.Prepared);
        Assert.Equal(first.FirstName, Assert.Single(result.Created).FirstName);
        var failure = Assert.Single(result.Failures);
        Assert.Equal(CreateRefTestsFailureStage.Invitation, failure.Stage);
        Assert.Equal(1, failure.InputIndex);
        Assert.Equal(next, failure.Participant);
        Assert.Single(work.Jobs);
        Assert.Single(work.Added);
        Assert.Equal(1, work.Saves);
        Assert.Equal(1, events.Created);
    }

    [Fact]
    public async Task PostCommitNotificationFailureCannotBeMistakenForAResubmittableRefusal()
    {
        var work = new GuardedWork();
        var callbacks = 0;
        var subscriptions = DispatchProxy.Create<IRefTestSubscriptionService, ExamSessionFixture.ServiceProxy>();
        ((ExamSessionFixture.ServiceProxy)(object)subscriptions).Call = (_, _) =>
        {
            callbacks++;
            return Task.FromException(new GroupRosterException(GroupRosterException.Stale));
        };
        var handler = new CreateRefTestsHandler(new FakeQuestions(), subscriptions, TimeProvider.System,
            FeatureCreationTests.Reader(Enabled), authorizeGroups: _ => Task.FromResult(Creator));
        var request = Command() with { GroupRoster = new([Bind(new(0))]) };
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => handler.HandleAsync(request, work, Ct));
        Assert.DoesNotContain(GroupRosterException.Stale, error.Message);
        Assert.Equal(1, callbacks);
        Assert.Equal(1, work.Saves);
        Assert.Equal(2, work.Added.Count);
        Assert.Equal(2, work.Jobs.Count);
    }

    [Fact]
    public async Task ACombinedRosterCanUseMoreThanOneChooserPageWithoutSavingAnAllFailedBatch()
    {
        var (subscriptions, events) = SubscriptionCounter.Create();
        var handler = new CreateRefTestsHandler(new FakeQuestions(), subscriptions, TimeProvider.System,
            FeatureCreationTests.Reader(Enabled), authorizeGroups: _ => Task.FromResult(Creator));
        var rows = Enumerable.Range(0, 21).Select(i =>
            new RefTestParticipant($"Row{i}", "Entry", $"row{i}@example.invalid")).ToArray();
        var command = Command(requiresApproval: true, participants: rows) with
        {
            GroupRoster = new([.. rows.Select((_, index) => Bind(new(index)))])
        };
        var work = new GuardedWork { FailApproval = true };
        var result = await handler.HandleAsync(command, work, Ct);
        Assert.Empty(result.Created);
        Assert.Equal(Enumerable.Range(0, rows.Length), result.Failures.Select(f => f.InputIndex!.Value));
        Assert.All(result.Failures, f => Assert.Equal(CreateRefTestsFailureStage.ApprovalNotification, f.Stage));
        Assert.Empty(work.Added);
        Assert.Empty(work.Jobs);
        Assert.Equal(0, work.Saves);
        Assert.Equal(0, events.Created);
    }
}
