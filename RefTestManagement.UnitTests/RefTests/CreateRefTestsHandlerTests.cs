using System.Reflection;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>
/// The creation use case without EF Core: an in-memory unit of work records what is staged and
/// saved, so the transaction rules can be checked directly.
/// </summary>
public sealed class CreateRefTestsHandlerTests
{
    private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    internal static CreateRefTestsCommand Command(
        bool requiresApproval = false,
        bool sendInvitations = true,
        params RefTestParticipant[] participants) =>
        new(
            participants.Length > 0 ? participants : [Ada, Grace],
            Guid.NewGuid(), "Season 2026",
            NumberOfQuestions: 2, MaxTimeInMinutes: 30,
            RandomQuestionsForEachUser: false, SpecificQuestionNumbers: null,
            SendAutomatedInvitations: sendInvitations, SendAutomatedResults: false,
            ScheduledAt: null, RequiresApproval: requiresApproval,
            CreatorName: "Creator", CreatorEmail: "creator@example.org");

    private static readonly RefTestParticipant Ada = new("Ada", "Lovelace", "ada@example.org");
    private static readonly RefTestParticipant Grace = new("Grace", "Hopper", "grace@example.org");

    private static CreateRefTestsHandler Handler(IRefTestSubscriptionService? subscriptions = null) =>
        new(new FakeQuestions(), subscriptions ?? SubscriptionCounter.Create().Service, new FixedTime(Now),
            FeatureCreationTests.Reader());

    [Fact]
    public async Task ConfirmationSnapshotsOneOpeningAndOneConfiguredIntervalForTheWholeBatch()
    {
        var clock = new FixedTime(Now);
        var defaults = SettingsBaseline.Default.Values with { ValiditySeconds = 5 * 60 * 60 };
        var handler = new CreateRefTestsHandler(new FakeQuestions(), SubscriptionCounter.Create().Service, clock,
            FeatureCreationTests.Reader(defaults));
        var work = new FakeUnitOfWork();
        var outcome = await handler.HandleAsync(Command(), work, TestContext.Current.CancellationToken);

        Assert.Equal(1, clock.Reads);
        Assert.Equal(2, outcome.Created.Count);
        Assert.All(outcome.Created, attempt =>
        {
            Assert.Equal(InvitationMode.AsSoonAsEligible, attempt.ScheduledInvitationMode);
            Assert.Equal(Now, attempt.CreatedAt);
            Assert.Equal(Now, attempt.ScheduledAt);
            Assert.Equal(Now.AddHours(5), attempt.StartBeforeUtc);
            Assert.Equal(1L, attempt.ScheduleRevision);
        });
    }

    [Theory]
    [InlineData(true, InvitationMode.AtOpening)]
    [InlineData(false, InvitationMode.Disabled)]
    public async Task LegacyInputBecomesAStoredWindowEvenWithInvitationsDisabled(bool automatic, InvitationMode mode)
    {
        var work = new FakeUnitOfWork();
        var opening = Now.AddDays(10);
        var result = await Handler().HandleAsync(Command(sendInvitations: automatic) with { ScheduledAt = opening },
            work, TestContext.Current.CancellationToken);

        Assert.All(result.Created, attempt =>
        {
            Assert.Equal(mode, attempt.ScheduledInvitationMode);
            Assert.Equal(opening, attempt.ScheduledAt);
            Assert.Equal(automatic ? opening : null, attempt.InvitationAtUtc);
            Assert.Equal(opening.AddDays(7), attempt.StartBeforeUtc);
        });
        Assert.Equal(automatic ? 2 : 0, work.Jobs.Count);
    }

    [Fact]
    public async Task ConflictingScheduleCannotResolveATitleDrawQuestionsOrStageWork()
    {
        var work = new FakeUnitOfWork();
        var questions = new FakeQuestions();
        var handler = new CreateRefTestsHandler(questions, SubscriptionCounter.Create().Service, new FixedTime(Now),
            FeatureCreationTests.Reader());
        var request = new RefTestScheduleRequest(InvitationMode.AtOpening, "UTC", Now.AddDays(1));
        var command = Command() with { Schedule = request };
        foreach (var invalid in new[]
        {
            command with { ScheduledAt = Now.AddDays(1) },
            command with { SendAutomatedInvitations = false },
            command with { Schedule = request with { Validity = TimeSpan.Zero } },
            command with { Schedule = request with { StartBefore = Now } },
            command with { Schedule = request with { Validity = TimeSpan.FromDays(2), StartBefore = Now.AddDays(3) } }
        })
        {
            await Assert.ThrowsAsync<RefTestValidationException>(() => handler.HandleAsync(
                invalid, work, TestContext.Current.CancellationToken, _ => throw new InvalidOperationException("Resolved title")));
        }

        Assert.Equal(0, questions.Draws);
        Assert.Equal(0, work.Saves);
        Assert.Empty(work.Added);
        Assert.Empty(work.Jobs);
    }

    [Fact]
    public async Task MissingSettingsCannotFallBackToCreationDefaultsEvenForALegacyCaller()
    {
        var work = new FakeUnitOfWork();
        var questions = new FakeQuestions();
        var handler = new CreateRefTestsHandler(questions, SubscriptionCounter.Create().Service, new FixedTime(Now), null);
        var error = await Assert.ThrowsAsync<SettingsValidationException>(() =>
            handler.HandleAsync(Command(), work, TestContext.Current.CancellationToken,
                _ => throw new InvalidOperationException("Resolved title")));
        Assert.Equal(FeatureAccess.Unavailable, error.Code);
        Assert.Equal(0, questions.Draws);
        Assert.Empty(work.Jobs);
        Assert.Equal(0, work.Saves);
    }

    [Theory]
    [InlineData(SettingId.FeatureCreateStandalone)]
    [InlineData(SettingId.FeatureCreateBatch)]
    [InlineData(SettingId.FeatureSubmitForApproval)]
    [InlineData(SettingId.FeatureChooseQuestions)]
    [InlineData(SettingId.FeatureIndividualDraw)]
    [InlineData(SettingId.FeatureCustomWindows)]
    [InlineData(SettingId.FeatureCustomScoring)]
    [InlineData(SettingId.FeatureCustomPublication)]
    [InlineData(SettingId.FeatureNewAutoInvitations)]
    [InlineData(SettingId.FeatureNewAutoResults)]
    public async Task DisabledOptionsCannotResolveATitleDrawOrStageWorkWithAnUnchangedMarker(SettingId feature)
    {
        var defaults = SettingsBaseline.Default.Values;
        var values = defaults with { Features = defaults.Features.With(feature, false) };
        var work = new FakeUnitOfWork();
        var questions = new FakeQuestions();
        var (subscriptions, counter) = SubscriptionCounter.Create();
        var handler = new CreateRefTestsHandler(questions, subscriptions, new FixedTime(Now),
            FeatureCreationTests.Reader(values), canOverrideScoring: true, canOverridePublication: true);
        var command = Command(requiresApproval: feature == SettingId.FeatureSubmitForApproval) with
        {
            ExpectedCreationMarker = ExamCreationDefaults.From(defaults, false).Marker,
            SpecificQuestionNumbers = feature == SettingId.FeatureChooseQuestions ? ["1", "2"] : null,
            RandomQuestionsForEachUser = feature == SettingId.FeatureIndividualDraw,
            ScheduledAt = feature == SettingId.FeatureCustomWindows ? Now.AddHours(1) : null,
            Scoring = feature == SettingId.FeatureCustomScoring ? new(defaults.Scoring, defaults.Scoring) : null,
            Publication = feature == SettingId.FeatureCustomPublication
                ? new(defaults.Standalone, RefTestPublicationDefaults.Revision, defaults.Standalone) : null,
            SendAutomatedResults = feature == SettingId.FeatureNewAutoResults
        };
        var error = await Assert.ThrowsAsync<SettingsValidationException>(() =>
            handler.HandleAsync(command, work, TestContext.Current.CancellationToken,
                _ => throw new InvalidOperationException("Resolved title")));
        Assert.Equal(FeatureAccess.Disabled, error.Code);
        Assert.Equal(feature, error.Id);
        Assert.Equal(0, questions.Draws);
        Assert.Empty(work.Jobs);
        Assert.Empty(work.Added);
        Assert.Equal(0, work.Saves);
        Assert.Equal(0, counter.Created);
    }

    [Fact]
    public async Task OverridePermissionsAreCheckedBeforeFeatureAvailability()
    {
        var defaults = SettingsBaseline.Default.Values;
        var values = defaults with { Features = defaults.Features.With(SettingId.FeatureCreateStandalone, false) };
        var handler = new CreateRefTestsHandler(new FakeQuestions(), SubscriptionCounter.Create().Service,
            new FixedTime(Now), FeatureCreationTests.Reader(values));
        var scoring = Command() with { Scoring = new(defaults.Scoring, defaults.Scoring) };
        var publication = Command() with { Publication = new(defaults.Standalone, 1, defaults.Standalone) };
        var work = new FakeUnitOfWork();
        var ct = TestContext.Current.CancellationToken;
        var scoringError = await Assert.ThrowsAsync<ScoringException>(() => handler.HandleAsync(scoring, work, ct));
        Assert.Equal(ScoringError.Forbidden, scoringError.Error);
        var releaseError = await Assert.ThrowsAsync<PublicationException>(() => handler.HandleAsync(publication, work, ct));
        Assert.Equal(PublicationError.Forbidden, releaseError.Error);
        Assert.Equal(0, work.Saves);
    }

    [Fact]
    public async Task FixedSelectionIsResolvedOnceBeforeTitleAndSharedInReviewedOrder()
    {
        var questions = new FakeQuestions { FixedIds = numbers => [.. numbers.Select(n => $"fixed-{n}")] };
        var work = new FakeUnitOfWork();
        var handler = new CreateRefTestsHandler(questions, SubscriptionCounter.Create().Service, new FixedTime(Now),
            FeatureCreationTests.Reader());
        var command = Command() with { SpecificQuestionNumbers = [" 02:3 ", "1.1"] };
        var created = await handler.HandleAsync(command, work, TestContext.Current.CancellationToken, _ =>
        {
            Assert.Equal(1, questions.Lookups);
            return Task.FromResult((command.TitleId, command.TitleValue));
        });

        Assert.Equal(1, questions.Lookups);
        Assert.Equal(0, questions.Draws);
        Assert.Equal(2, created.Created.Count);
        Assert.All(created.Created, test => Assert.Equal(["fixed-02:3", "fixed-1.1"], test.QuestionIds));
        Assert.Equal(1, work.Saves);
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public async Task RandomSelectionsRetainTheirDrawFrequency(bool individual, int draws)
    {
        var questions = new FakeQuestions();
        var handler = new CreateRefTestsHandler(questions, SubscriptionCounter.Create().Service, new FixedTime(Now),
            FeatureCreationTests.Reader());
        var outcome = await handler.HandleAsync(Command() with { RandomQuestionsForEachUser = individual },
            new FakeUnitOfWork(), TestContext.Current.CancellationToken);
        Assert.Equal(2, outcome.Created.Count);
        Assert.Equal(draws, questions.Draws);
        Assert.Equal(0, questions.Lookups);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingFixedNumbersNeverReachTitleOrSideEffectsAndCancellationIsPreserved(bool throws)
    {
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var questions = new FakeQuestions { FixedIds = _ => ["one"] };
        var work = new FakeUnitOfWork();
        var (subscriptions, counter) = SubscriptionCounter.Create();
        var handler = new CreateRefTestsHandler(questions, subscriptions, new FixedTime(Now),
            FeatureCreationTests.Reader());
        var command = Command() with { SpecificQuestionNumbers = ["1", "2"] };
        Task Submit() => handler.HandleAsync(command, work, cancel.Token,
            _ => throw new InvalidOperationException("Resolved title"));
        var error = await Assert.ThrowsAsync<FixedQuestionSelectionException>(Submit);
        Assert.Equal("REFTEST_QUESTIONS_MISSING", error.Code);
        questions.FixedIds = _ =>
        {
            cancel.Cancel();
            if (throws) throw new OperationCanceledException(cancel.Token);
            return ["one"];
        };
        await Assert.ThrowsAnyAsync<OperationCanceledException>(Submit);
        Assert.Equal(2, questions.Lookups);
        Assert.Equal(0, questions.Draws);
        Assert.Empty(work.Jobs);
        Assert.Empty(work.Added);
        Assert.Equal(0, work.Saves);
        Assert.Equal(0, counter.Created);
    }

    [Fact]
    public async Task InvitationsAreStagedAndEverythingIsSavedOnce()
    {
        var unitOfWork = new FakeUnitOfWork();
        var (subscriptions, counter) = SubscriptionCounter.Create();

        var outcome = await Handler(subscriptions).HandleAsync(Command(), unitOfWork, CancellationToken.None);

        Assert.Empty(outcome.Failures);
        Assert.Equal(["ada@example.org", "grace@example.org"], outcome.Created.Select(r => r.Email));
        Assert.Equal(outcome.Created, unitOfWork.Added);
        Assert.Equal(2, unitOfWork.Jobs.Count(job => job.StartsWith("invitation:")));
        Assert.Equal(1, unitOfWork.Saves);
        Assert.Equal(2, counter.Created);
        Assert.All(outcome.Created, refTest => Assert.Equal(Now, refTest.CreatedAt));
    }

    [Fact]
    public async Task ApprovalFlowStagesOneNotificationAndNoInvitations()
    {
        var unitOfWork = new FakeUnitOfWork();

        var outcome = await Handler().HandleAsync(Command(requiresApproval: true), unitOfWork, CancellationToken.None);

        Assert.Empty(outcome.Failures);
        Assert.Equal(["approval:2"], unitOfWork.Jobs);
        Assert.All(outcome.Created, refTest => Assert.Equal(RefTestStatus.PendingApproval, refTest.Status));
        Assert.Equal(1, unitOfWork.Saves);
    }

    [Fact]
    public async Task AFailedInvitationDropsOnlyThatRefTestAndItsStagedJob()
    {
        var unitOfWork = new FakeUnitOfWork { FailInvitationFor = "grace@example.org" };

        var outcome = await Handler().HandleAsync(Command(), unitOfWork, CancellationToken.None);

        var created = Assert.Single(outcome.Created);
        Assert.Equal("ada@example.org", created.Email);
        var failure = Assert.Single(outcome.Failures);
        Assert.Equal(CreateRefTestsFailureStage.Invitation, failure.Stage);
        Assert.Equal(Grace, failure.Participant);
        Assert.NotNull(failure.RefTestId);
        Assert.Equal([$"invitation:{created.Id}"], unitOfWork.Jobs);
        Assert.Equal(1, unitOfWork.Saves);
    }

    [Fact]
    public async Task AFailedApprovalNotificationSavesNothing()
    {
        var unitOfWork = new FakeUnitOfWork { FailApproval = true };
        var (subscriptions, counter) = SubscriptionCounter.Create();

        var outcome = await Handler(subscriptions).HandleAsync(Command(requiresApproval: true), unitOfWork, CancellationToken.None);

        Assert.Empty(outcome.Created);
        Assert.Equal(2, outcome.Failures.Count);
        Assert.All(outcome.Failures, f => Assert.Equal(CreateRefTestsFailureStage.ApprovalNotification, f.Stage));
        Assert.Empty(unitOfWork.Jobs);
        Assert.Empty(unitOfWork.Added);
        Assert.Equal(0, unitOfWork.Saves);
        Assert.Equal(0, counter.Created);
    }

    [Fact]
    public async Task AnInvalidParticipantIsReportedAndTheRestAreCreated()
    {
        var unitOfWork = new FakeUnitOfWork();
        var invalid = new RefTestParticipant("", "Nobody", "nobody@example.org");

        var outcome = await Handler().HandleAsync(
            Command(sendInvitations: false, participants: [Ada, invalid]), unitOfWork, CancellationToken.None);

        Assert.Equal("ada@example.org", Assert.Single(outcome.Created).Email);
        var failure = Assert.Single(outcome.Failures);
        Assert.Equal(CreateRefTestsFailureStage.Build, failure.Stage);
        Assert.IsType<ArgumentException>(failure.Exception);
        Assert.Empty(unitOfWork.Jobs);
    }

    [Fact]
    public async Task CancellationStopsTheBatchInsteadOfBeingReportedAsAFailure()
    {
        using var cts = new CancellationTokenSource();
        var unitOfWork = new FakeUnitOfWork { CancelOnInvitation = cts };

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            Handler().HandleAsync(Command(), unitOfWork, cts.Token));
        Assert.Equal(0, unitOfWork.Saves);
    }

    internal class FakeUnitOfWork : IRefTestUnitOfWork
    {
        public List<string> Jobs { get; } = [];
        public List<RefTest> Added { get; } = [];
        public int Saves { get; private set; }
        public string? FailInvitationFor { get; init; }
        public Func<RefTest, bool>? FailInvitationWhen { get; init; }
        public bool FailApproval { get; init; }
        public CancellationTokenSource? CancelOnInvitation { get; init; }

        public void AddRefTests(IEnumerable<RefTest> refTests) => Added.AddRange(refTests);

        public Task<IReadOnlyList<RefTest>> GetRefTestsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<RefTest?> RevertRefTestAsync(RefTest refTest, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task StageResultEmailAsync(ResultEmailPayload payload, DateTime? executeAfter, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task ClearPersonalDataExportRequestsAsync(string email, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task<RefTest?> DiscardChangesAsync(RefTest refTest, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task CancelPendingJobsAsync(Guid refTestId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task CancelPendingResultEmailsAsync(Guid refTestId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task StageApprovalDecisionEmailAsync(ApprovalDecisionEmailPayload payload, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task StageInvitationEmailAsync(RefTest refTest, DateTime? executeAfter, CancellationToken cancellationToken,
            InvitationIntent intent = InvitationIntent.Automatic)
        {
            Jobs.Add($"invitation:{refTest.Id}");
            if (CancelOnInvitation is not null)
            {
                CancelOnInvitation.Cancel();
                cancellationToken.ThrowIfCancellationRequested();
            }

            // Fails after staging, as a real enqueue can: the partly staged job must be discarded.
            if (refTest.Email == FailInvitationFor || FailInvitationWhen?.Invoke(refTest) == true)
                throw new InvalidOperationException("token protection failed");
            return Task.CompletedTask;
        }

        public Task StageApprovalNotificationAsync(ApprovalNotificationEmailPayload payload, CancellationToken cancellationToken)
        {
            Jobs.Add($"approval:{payload.RefTests.Count}");
            if (FailApproval)
                throw new InvalidOperationException("payload could not be built");
            return Task.CompletedTask;
        }

        public Action BeginJobStaging()
        {
            var count = Jobs.Count;
            return () => Jobs.RemoveRange(count, Jobs.Count - count);
        }

        public virtual Task SaveChangesAsync(CancellationToken cancellationToken)
        {
            Saves++;
            return Task.CompletedTask;
        }
    }

    internal sealed class FakeQuestions : IIhfRulesQuestionsService
    {
        public int Draws { get; private set; }
        public int Lookups { get; private set; }
        public Func<List<string>, List<string>>? FixedIds { get; set; }

        public Task<List<string>> GetRandomQuestionIdsAsync(int count, CancellationToken cancellationToken = default)
        {
            Draws++;
            return Task.FromResult<List<string>>([.. Enumerable.Range(1, count).Select(i => $"q{i}")]);
        }

        public Task<List<string>> GetQuestionIdsByNumberAsync(List<string> numbers, CancellationToken cancellationToken = default)
        {
            Lookups++;
            return Task.FromResult(FixedIds?.Invoke(numbers) ?? throw new NotSupportedException());
        }

        public Task<List<Question>> GetQuestionsByIdAsync(IReadOnlyList<string> ids, bool includeNumber = false,
            bool includeIsCorrect = false, bool randomAnswerOrder = true, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<List<Question>> SearchQuestionsByNumberAsync(string? number, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<List<Question>> GetQuestionsByNumberAsync(List<string> numbers, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ScoreCalculation> CalculateScoreAsync(IReadOnlyList<string> questionIds,
            IReadOnlyList<string> selectedAnswerIds, ScoringPolicy policy, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }

    public class SubscriptionCounter : DispatchProxy
    {
        public int Created { get; private set; }

        public static (IRefTestSubscriptionService Service, SubscriptionCounter Counter) Create()
        {
            var service = DispatchProxy.Create<IRefTestSubscriptionService, SubscriptionCounter>();
            return (service, (SubscriptionCounter)(object)service);
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(IRefTestSubscriptionService.PublishRefTestCreatedAsync))
                throw new NotSupportedException(targetMethod?.Name);
            Created++;
            return Task.CompletedTask;
        }
    }

    private sealed class FixedTime(DateTime now) : TimeProvider
    {
        public int Reads { get; private set; }
        public override DateTimeOffset GetUtcNow() => new(now.AddSeconds(Reads++));
    }
}
