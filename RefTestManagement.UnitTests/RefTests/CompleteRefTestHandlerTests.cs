using System.Reflection;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>RefTest completion against an in-memory unit of work.</summary>
public sealed class CompleteRefTestHandlerTests
{
    internal static readonly ScoreConfiguration Rules = new()
    {
        Correct = 1, InCorrect = -1, PenalizeGuessingStrategy = false
    };

    private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private static RefTest InProgress(bool sendResults, DateTime startedAt)
    {
        var refTest = RefTest.Create(Guid.NewGuid(), "Ada", "Lovelace", "ada@example.org", 2, 30, ["q1", "q2"],
            sendInvitationAutomatically: false, sendResultsAutomatically: sendResults, now: startedAt);
        refTest.AcceptPrivacyNotice("v1", startedAt);
        refTest.Start("v1", startedAt);
        return refTest;
    }

    private static (CompleteRefTestHandler, Recorder) Handler(int delayMinutes = 0)
    {
        var (subscriptions, recorder) = Recorder.Create();
        return (new CompleteRefTestHandler(new FakeScoring(), subscriptions,
            new EmailConfiguration { ScheduledDelayMinutes = delayMinutes }, new FixedTime(Now), Rules), recorder);
    }

    [Fact]
    public async Task ExpirationCannotCompleteAnExtendedAttempt()
    {
        var test = InProgress(true, Now.AddMinutes(-32));
        test.ExtendTime(15);
        var (handler, events) = Handler();
        var work = new FakeUnitOfWork();

        await Assert.ThrowsAsync<InvalidRefTestStatusException>(() => handler.HandleAsync(test, [], null,
            RefTestCompletionSource.ExpirationService, work, TestContext.Current.CancellationToken));

        Assert.Equal(RefTestStatus.InProgress, test.Status);
        Assert.Empty(work.Log);
        Assert.Equal(0, events.Count);
    }

    [Fact]
    public async Task CompletionScoresStagesTheDelayedResultEmailSavesOnceThenPublishes()
    {
        var refTest = InProgress(sendResults: true, Now.AddMinutes(-10));
        var unitOfWork = new FakeUnitOfWork();
        var (handler, recorder) = Handler(delayMinutes: 15);

        await handler.HandleAsync(refTest, ["a1"], "nl", RefTestCompletionSource.Participant, unitOfWork, CancellationToken.None);

        Assert.Equal(RefTestStatus.Completed, refTest.Status);
        Assert.Equal(Now, refTest.CompletedAt);
        Assert.Equal(Now.AddMinutes(15), refTest.AutomaticResultDueAt);
        Assert.True(refTest.ResultScheduleKnown);
        Assert.Equal(["q2"], refTest.WrongQuestionIds);
        Assert.Equal([$"result:{refTest.Id}:{Now.AddMinutes(15):O}", "save"], unitOfWork.Log);
        Assert.Equal(1, recorder.Count);
    }

    [Fact]
    public async Task NoResultEmailWhenResultsAreNotSentAutomatically()
    {
        var refTest = InProgress(sendResults: false, Now.AddMinutes(-10));
        var unitOfWork = new FakeUnitOfWork();
        var (handler, _) = Handler();

        await handler.HandleAsync(refTest, ["a1"], null, RefTestCompletionSource.Participant, unitOfWork, CancellationToken.None);

        Assert.True(refTest.ResultScheduleKnown);
        Assert.Null(refTest.AutomaticResultDueAt);
        Assert.Equal(["save"], unitOfWork.Log);
    }

    [Fact]
    public async Task OnlyTheExpirationServiceMayCompleteAfterTheDeadline()
    {
        var bank = new FakeScoring();
        var (events, _) = Recorder.Create();
        var handler = new CompleteRefTestHandler(bank, events, new EmailConfiguration(), new FixedTime(Now), Rules);
        var participant = InProgress(sendResults: false, Now.AddHours(-2));
        var expired = InProgress(sendResults: false, Now.AddHours(-2));

        await Assert.ThrowsAsync<InvalidRefTestStatusException>(() => handler.HandleAsync(
            participant, [], null, RefTestCompletionSource.Participant, new FakeUnitOfWork(), CancellationToken.None));
        Assert.Equal(0, bank.Reads);
        await handler.HandleAsync(
            expired, [], null, RefTestCompletionSource.ExpirationService, new FakeUnitOfWork(), CancellationToken.None);

        Assert.Equal(RefTestStatus.InProgress, participant.Status);
        Assert.Equal(RefTestStatus.Completed, expired.Status);
    }

    [Fact]
    public async Task ARefTestThatIsNotInProgressIsRejectedBeforeScoring()
    {
        var pending = RefTest.Create(Guid.NewGuid(), "Ada", "Lovelace", "ada@example.org", 2, 30, ["q1", "q2"],
            sendInvitationAutomatically: false, sendResultsAutomatically: false);
        var unitOfWork = new FakeUnitOfWork();
        var (handler, _) = Handler();

        await Assert.ThrowsAsync<InvalidRefTestStatusException>(() => handler.HandleAsync(
            pending, [], null, RefTestCompletionSource.Participant, unitOfWork, CancellationToken.None));
        Assert.Empty(unitOfWork.Log);
    }

    [Theory]
    [InlineData("short")]
    [InlineData("foreign-selection")]
    [InlineData("foreign-question")]
    [InlineData("foreign-answer")]
    [InlineData("partial-score")]
    public async Task InconsistentAssignmentCannotPersistResults(string failure)
    {
        var test = InProgress(true, Now.AddMinutes(-10));
        var bank = new FakeScoring();
        if (failure == "short") bank.Questions.RemoveAt(1);
        if (failure == "partial-score") bank.Score = bank.Score with { AnswerTotal = 1 };
        if (failure == "foreign-answer") bank.Score = bank.Score with { WrongAnswerIds = ["unknown"] };
        if (failure == "foreign-question") bank.Score = bank.Score with { WrongQuestionIds = ["unknown"] };
        var work = new FakeUnitOfWork();
        var (events, recorder) = Recorder.Create();
        var handler = new CompleteRefTestHandler(bank, events, new EmailConfiguration(), new FixedTime(Now), Rules);
        var answer = failure == "foreign-selection" ? "unknown" : "a1";
        await Assert.ThrowsAsync<RefTestValidationException>(() => handler.HandleAsync(test, [answer], "en",
            RefTestCompletionSource.Participant, work, TestContext.Current.CancellationToken));
        Assert.Equal(RefTestStatus.InProgress, test.Status);
        Assert.Empty(work.Log);
        Assert.Equal(0, recorder.Count);
    }

    [Theory]
    [InlineData("impossible")]
    [InlineData("points")]
    [InlineData("percentage")]
    [InlineData("non-finite")]
    [InlineData("almost-equal")]
    [InlineData("wrong-question")]
    [InlineData("correct-answer-as-wrong")]
    [InlineData("unselected-distractor")]
    [InlineData("duplicate")]
    public async Task InvalidScoresPreserveProgressAndAValidRetryCompletesOnce(string failure)
    {
        var test = InProgress(true, Now.AddMinutes(-10));
        test.SaveProgress(1, ["a1"], "en", Now.AddMinutes(-1));
        var bank = new FakeScoring();
        var valid = bank.Score;
        bank.Score = failure switch
        {
            "impossible" => valid with { AnswerScore = 99, Percentage = 150 },
            "points" => valid with { AnswerScore = 2, Percentage = 100 },
            "percentage" => valid with { Percentage = 80 },
            "non-finite" => valid with { Percentage = double.NaN },
            "almost-equal" => valid with { Percentage = 49.99999999999 },
            "wrong-question" => valid with { WrongQuestionIds = ["q1"] },
            "correct-answer-as-wrong" => valid with { WrongAnswerIds = ["a1"] },
            "unselected-distractor" => valid with { WrongAnswerIds = ["b2"] },
            "duplicate" => valid with { WrongQuestionIds = ["q2", "q2"] },
            _ => throw new ArgumentOutOfRangeException(nameof(failure))
        };
        var work = new FakeUnitOfWork();
        var (events, recorder) = Recorder.Create();
        var handler = new CompleteRefTestHandler(bank, events, new EmailConfiguration(), new FixedTime(Now), Rules);
        var ct = TestContext.Current.CancellationToken;
        Task Submit() => handler.HandleAsync(test, ["a1"], "en", RefTestCompletionSource.Participant, work, ct);

        await Assert.ThrowsAsync<RefTestValidationException>(Submit);
        Assert.Equal(RefTestStatus.InProgress, test.Status);
        Assert.Equal(["a1"], test.SelectedAnswerIds);
        Assert.Null(test.CompletedAt);
        Assert.Empty(work.Log);
        Assert.Equal(0, recorder.Count);

        bank.Score = valid;
        await Submit();
        Assert.Equal(RefTestStatus.Completed, test.Status);
        Assert.Equal(50, test.Percentage);
        Assert.Single(work.Log, item => item.StartsWith("result:", StringComparison.Ordinal));
        Assert.Equal(1, recorder.Count);
    }

    [Theory]
    [InlineData(false, false, 1, 33.33)]
    [InlineData(false, true, 0, 0)]
    [InlineData(true, false, 0, 0)]
    [InlineData(true, true, -1, -33.333)]
    public void ScoringHonorsPartialCreditGuessingAndPerQuestionFloor(
        bool penalizeGuessing, bool allowNegative, int points, double percentage)
    {
        var first = FakeScoring.Item(1);
        first.Answers.Add(first.Answers[0] with { Id = "extra" });
        var rules = new ScoreConfiguration
        {
            Correct = 1, InCorrect = -1, NegativeScore = allowNegative,
            PenalizeGuessingStrategy = penalizeGuessing
        };
        // Selecting everything on q1 earns 1 unless guessing is penalized.
        // On q2 only the distractor is selected, earning -1 before the optional floor.
        var score = new ScoreCalculation(0, points, 2, 3, percentage, ["q2", "q1"], ["b2", "b1"]);
        void Validate(ScoreCalculation result) => QuestionSetValidator.ValidateScore(
            [first, FakeScoring.Item(2)], ["a1", "extra", "b1", "b2"], result, rules);
        Validate(score);
        Assert.Throws<RefTestValidationException>(() => Validate(score with { WrongAnswerIds = ["b1", "b1"] }));
        Assert.Throws<RefTestValidationException>(() => Validate(score with { WrongAnswerIds = ["b2"] }));
        Assert.Throws<RefTestValidationException>(() => Validate(score with { AnswerScore = points + 1 }));
    }

    [Fact]
    public void MissingCorrectOptionsUseTheConfiguredPenaltyAndDoNotCountAsSelectedDistractors()
    {
        var first = FakeScoring.Item(1);
        first.Answers.Add(first.Answers[0] with { Id = "extra" });
        var rules = new ScoreConfiguration { Correct = 2, NotAnswered = -1 };
        var score = new ScoreCalculation(0, 1, 1, 2, 50, ["q1"], []);
        QuestionSetValidator.ValidateScore([first], ["a1"], score, rules);
        Assert.Throws<RefTestValidationException>(() => QuestionSetValidator.ValidateScore(
            [first], ["a1"], score with { WrongAnswerIds = ["extra"] }, rules));
    }

    [Theory]
    [InlineData(1, 0.63, 0.62)]
    [InlineData(3, 1.87, 1.88)]
    public void PercentageUsesTheBanksRoundingAtMidpoints(int points, double formatted, double incorrect)
    {
        var questions = Enumerable.Range(1, 160).Select(FakeScoring.Item).ToList();
        var answers = questions.Take(points).Select(q => q.Answers[0].Id).ToList();
        var score = new ScoreCalculation(points, points, 160, 160, formatted,
            questions.Skip(points).Select(q => q.Id).ToList(), []);
        QuestionSetValidator.ValidateScore(questions, answers, score, Rules);
        Assert.Throws<RefTestValidationException>(() => QuestionSetValidator.ValidateScore(
            questions, answers, score with { Percentage = incorrect }, Rules));
    }

    internal sealed class FakeScoring(Func<Task>? duringScore = null) : IIhfRulesQuestionsService
    {
        public List<Question> Questions { get; set; } = [Item(1), Item(2)];
        public ScoreCalculation Score { get; set; } = new(1, 1, 2, 2, 50, ["q2"], []);
        public int Reads { get; private set; }
        public Func<Task>? DuringRead { get; set; }

        public static Question Item(int index) => new($"q{index}", new Dictionary<string, string> { ["en"] = "Question" },
            [new Answer($"a{index}", new Dictionary<string, string> { ["en"] = "Answer" }) { IsCorrect = true },
             new Answer($"b{index}", new Dictionary<string, string> { ["en"] = "Distractor" })]);

        public async Task<ScoreCalculation> CalculateScoreAsync(IReadOnlyList<string> questionIds,
            IReadOnlyList<string> selectedAnswerIds, CancellationToken cancellationToken = default)
        {
            if (duringScore != null) await duringScore();
            return selectedAnswerIds.Count == 0
                ? new ScoreCalculation(0, 0, 2, 2, 0, ["q1", "q2"], [])
                : Score;
        }

        public Task<List<string>> GetRandomQuestionIdsAsync(int count, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<List<string>> GetQuestionIdsByNumberAsync(List<string> numbers, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public async Task<List<Question>> GetQuestionsByIdAsync(IReadOnlyList<string> ids, bool includeNumber = false,
            bool includeIsCorrect = false, bool randomAnswerOrder = true, CancellationToken cancellationToken = default)
        {
            Reads++;
            if (DuringRead != null) await DuringRead();
            return Questions;
        }
        public Task<List<Question>> SearchQuestionsByNumberAsync(string? number, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<List<Question>> GetQuestionsByNumberAsync(List<string> numbers, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private sealed class FakeUnitOfWork : IRefTestUnitOfWork
    {
        public List<string> Log { get; } = [];

        public Task StageResultEmailAsync(ResultEmailPayload payload, DateTime? executeAfter, CancellationToken cancellationToken)
        {
            Log.Add($"result:{payload.RefTestId}:{executeAfter:O}");
            return Task.CompletedTask;
        }

        public Task SaveChangesAsync(CancellationToken cancellationToken)
        {
            Log.Add("save");
            return Task.CompletedTask;
        }

        public Task<IReadOnlyList<RefTest>> GetRefTestsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) => throw new NotSupportedException();
        public void AddRefTests(IEnumerable<RefTest> refTests) => throw new NotSupportedException();
        public Task<RefTest?> RevertRefTestAsync(RefTest refTest, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<RefTest?> DiscardChangesAsync(RefTest refTest, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task CancelPendingJobsAsync(Guid refTestId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task<bool> ReconcileDeliveryAsync(RefTest test, bool invitation, bool disable, CancellationToken ct) => Task.FromResult(false);
        public Task<InvitationIntent?> CancelInvitationsAsync(Guid id, string previousToken, CancellationToken cancellationToken) => Task.FromResult<InvitationIntent?>(null);
        public Task CancelPendingResultEmailsAsync(Guid refTestId, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task StageInvitationEmailAsync(RefTest refTest, DateTime? executeAfter, CancellationToken cancellationToken, DeliveryOrigin origin = DeliveryOrigin.Automatic) => throw new NotSupportedException();
        public Task StageApprovalNotificationAsync(ApprovalNotificationEmailPayload payload, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task StageApprovalDecisionEmailAsync(ApprovalDecisionEmailPayload payload, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Task ClearPersonalDataExportRequestsAsync(string email, CancellationToken cancellationToken) => throw new NotSupportedException();
        public Action BeginJobStaging() => throw new NotSupportedException();
    }

    public class Recorder : DispatchProxy
    {
        public int Count { get; private set; }

        public static (IRefTestSubscriptionService Service, Recorder Recorder) Create()
        {
            var service = DispatchProxy.Create<IRefTestSubscriptionService, Recorder>();
            return (service, (Recorder)(object)service);
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(IRefTestSubscriptionService.PublishRefTestCompletedAsync))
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
