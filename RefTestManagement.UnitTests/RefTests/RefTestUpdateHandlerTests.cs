using System.Reflection;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>Single-RefTest update use cases against an in-memory unit of work.</summary>
public sealed class RefTestUpdateHandlerTests
{
    private static readonly DateTime Now = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private static InvitationUpdatePolicy Policy(bool allow = true, InvitationIntent? pending = null) =>
        new(new FixedTime(Now), TimeSpan.FromDays(7), () => Task.FromResult(allow),
            (_, _) => Task.FromResult<(InvitationIntent, DateTime)?>(pending is { } intent
                ? (intent, Now.AddHours(1)) : null));

    private static FeatureAccess Disabled(SettingId feature) =>
        FeatureCreationTests.Access(SettingsBaseline.Default.Values with { Features = FeatureSelection.Defaults.With(feature, false) });

    private static RefTest Pending(bool invitationSent = false, bool sendInvitations = false)
    {
        var refTest = RefTest.Create(Guid.NewGuid(), "Ada", "Lovelace", "ada@example.org", 2, 30, ["q1", "q2"],
            sendInvitationAutomatically: sendInvitations, sendResultsAutomatically: false, now: Now.AddHours(-1));
        if (invitationSent)
            refTest.SendInvitation(Now.AddHours(-1));
        return refTest;
    }

    private static RefTest Completed()
    {
        var refTest = Pending(invitationSent: true);
        refTest.AcceptPrivacyNotice("v1", Now.AddMinutes(-50));
        refTest.Start("v1", Now.AddMinutes(-50));
        refTest.Complete(1, 1, 2, 50, ["a1"], ["q2"], ["a2"], now: Now.AddMinutes(-30));
        refTest.AdoptPublication(RefTestPublicationDefaults.Adopt(false, true, Now),
            new(Guid.NewGuid(), new(Now, PublicationTrigger.Adoption, null)), false);
        return refTest;
    }

    [Fact]
    public async Task OptOutAndBasicCorrectionsRemainAvailableWithoutSettings()
    {
        var ct = TestContext.Current.CancellationToken;
        var attempt = Pending(sendInvitations: true);
        var work = new FakeUnitOfWork(attempt);
        await RefTestUpdateHandler.UpdateDetailsAsync(attempt.Id, "Test", "Correction", attempt.Email, false, work, ct);
        await RefTestUpdateHandler.UpdateNotificationSettingsAsync(attempt.Id, false, false, work, ct, Policy());
        Assert.False(attempt.SendInvitationsAutomatically);
        Assert.Equal(["save", "save"], work.Log);
        var missing = await Assert.ThrowsAsync<SettingsValidationException>(() =>
            RefTestUpdateHandler.UpdateNotificationSettingsAsync(attempt.Id, false, true, work, ct, Policy()));
        Assert.Equal(FeatureAccess.Unavailable, missing.Code);
        Assert.False(attempt.SendResultsAutomatically);
    }

    [Theory]
    [InlineData(SettingId.FeatureChangeNotifications)]
    [InlineData(SettingId.FeatureNewAutoInvitations)]
    [InlineData(SettingId.FeatureNewAutoResults)]
    public async Task EnablingBothNotificationsRefusesTheWholeChangeWhenOneIsDisabled(SettingId feature)
    {
        var attempt = Pending();
        var work = new FakeUnitOfWork(attempt);
        var token = attempt.Token;
        var refusal = await Assert.ThrowsAsync<SettingsValidationException>(() =>
            RefTestUpdateHandler.UpdateNotificationSettingsAsync(attempt.Id, true, true, work,
                TestContext.Current.CancellationToken, Policy(), Disabled(feature)));
        Assert.Equal(feature, refusal.Id);
        Assert.Equal(token, attempt.Token);
        Assert.False(attempt.SendInvitationsAutomatically);
        Assert.False(attempt.SendResultsAutomatically);
        Assert.Empty(work.Log);
    }

    [Theory]
    [InlineData(SettingId.FeatureRequestInvitations, false)]
    [InlineData(SettingId.FeatureDispatchInvitations, false)]
    [InlineData(SettingId.FeatureRotateLink, true)]
    [InlineData(SettingId.FeatureRequestInvitations, true)]
    [InlineData(SettingId.FeatureDispatchInvitations, true)]
    public async Task ABlockedReplacementLeavesTheDeliveredCredentialAddressAndExportsUntouched(
        SettingId feature, bool rotation)
    {
        var attempt = Pending(invitationSent: true);
        var original = (attempt.Token, attempt.Email, attempt.InvitationSentAt);
        var work = new FakeUnitOfWork(attempt);
        var ct = TestContext.Current.CancellationToken;
        var refusal = await Assert.ThrowsAsync<SettingsValidationException>(() => rotation
            ? RefTestUpdateHandler.RegenerateTokenAsync(attempt.Id, work, ct, Policy(), Disabled(feature))
            : RefTestUpdateHandler.UpdateDetailsAsync(attempt.Id, "Test", "Changed", "changed@example.invalid",
                true, work, ct, Policy(), Disabled(feature)));
        Assert.Equal(feature, refusal.Id);
        Assert.Equal(original, (attempt.Token, attempt.Email, attempt.InvitationSentAt));
        Assert.Empty(work.Log);
    }

    [Fact]
    public async Task AnExistingManualRequestCannotBeRotatedDuringADispatchPause()
    {
        var attempt = Pending();
        var original = attempt.Token;
        var work = new FakeUnitOfWork(attempt);
        var refusal = await Assert.ThrowsAsync<SettingsValidationException>(() =>
            RefTestUpdateHandler.RegenerateTokenAsync(attempt.Id, work, TestContext.Current.CancellationToken,
                Policy(pending: InvitationIntent.Manual), Disabled(SettingId.FeatureDispatchInvitations)));
        Assert.Equal(SettingId.FeatureDispatchInvitations, refusal.Id);
        Assert.Equal(original, attempt.Token);
        Assert.Empty(work.Log);
    }

    [Fact]
    public async Task LegacyToggleKeepsAnExistingManualJobWithoutASecondSend()
    {
        var attempt = Pending(sendInvitations: true);
        var original = attempt.Token;
        var work = new FakeUnitOfWork(attempt);

        await RefTestUpdateHandler.UpdateNotificationSettingsAsync(attempt.Id, false, null, work,
            TestContext.Current.CancellationToken, Policy(allow: false, pending: InvitationIntent.Manual));

        Assert.False(attempt.SendInvitationsAutomatically);
        Assert.Equal(original, attempt.Token);
        Assert.Equal(["save"], work.Log);
    }

    [Fact]
    public async Task ChangingSettingsPreservesAnExplicitPendingRequestWithoutRotatingItsLink()
    {
        var attempt = Pending(sendInvitations: true);
        attempt.ReplaceSchedule(new RefTestSchedule(InvitationMode.AtOpening,
            Now.AddHours(1), Now.AddHours(1), Now.AddHours(2), "UTC"));
        var oldToken = attempt.Token;
        var work = new FakeUnitOfWork(attempt);

        await RefTestUpdateHandler.UpdateNotificationSettingsAsync(attempt.Id, false, null, work,
            TestContext.Current.CancellationToken, Policy(pending: InvitationIntent.Manual));

        Assert.False(attempt.SendInvitationsAutomatically);
        Assert.Equal(oldToken, attempt.Token);
        Assert.Equal((InvitationIntent.Manual, Now.AddHours(1)), work.Invitation);
        Assert.Equal([$"invitation:{attempt.Id}", "save"], work.Log);
    }

    [Theory]
    [InlineData(InvitationIntent.Automatic)]
    [InlineData(InvitationIntent.Manual)]
    public async Task TokenRotationRestagesTheExistingRequestWithItsOriginalIntentAndDispatch(InvitationIntent intent)
    {
        var attempt = Pending(sendInvitations: intent == InvitationIntent.Automatic);
        var token = attempt.Token;
        var work = new FakeUnitOfWork(attempt);

        await RefTestUpdateHandler.RegenerateTokenAsync(attempt.Id, work, TestContext.Current.CancellationToken,
            Policy(pending: intent), Disabled(SettingId.FeatureRequestInvitations));

        Assert.NotEqual(token, attempt.Token);
        Assert.Equal((intent, Now.AddHours(1)), work.Invitation);
        Assert.Equal([$"invitation:{attempt.Id}", "save"], work.Log);
    }

    [Theory]
    [InlineData("details", true)]
    [InlineData("details", false)]
    [InlineData("enable", true)]
    [InlineData("enable", false)]
    [InlineData("rotate", true)]
    [InlineData("rotate", false)]
    public async Task RejectedUpdateLeavesCredentialsAndDetailsIntact(string operation, bool closed)
    {
        var attempt = Pending(invitationSent: operation != "enable");
        if (closed)
            attempt.ReplaceSchedule(new RefTestSchedule(InvitationMode.Disabled, null, Now.AddHours(-2), Now, "UTC"));
        var previous = (attempt.Token, attempt.Email, attempt.InvitationSentAt, attempt.ScheduleRevision);
        var work = new FakeUnitOfWork(attempt);
        var policy = Policy(allow: closed);
        var ct = TestContext.Current.CancellationToken;

        Task<RefTest> Change() => operation switch
        {
            "details" => RefTestUpdateHandler.UpdateDetailsAsync(attempt.Id, "Test", "Changed",
                "changed@example.invalid", true, work, ct, policy, FeatureCreationTests.Access()),
            "enable" => RefTestUpdateHandler.UpdateNotificationSettingsAsync(attempt.Id, true, null, work, ct,
                policy, FeatureCreationTests.Access()),
            _ => RefTestUpdateHandler.RegenerateTokenAsync(attempt.Id, work, ct, policy, FeatureCreationTests.Access())
        };
        if (closed)
            await Assert.ThrowsAsync<RefTestExpiredException>(Change);
        else
            await Assert.ThrowsAsync<UnauthorizedAccessException>(Change);

        Assert.Equal(previous, (attempt.Token, attempt.Email, attempt.InvitationSentAt, attempt.ScheduleRevision));
        Assert.False(attempt.SendInvitationsAutomatically);
        Assert.Empty(work.Log);
    }

    [Fact]
    public async Task ChangingTheEmailClearsOldExportsAndReinvitesWhenAsked()
    {
        var refTest = Pending(invitationSent: true);
        var unitOfWork = new FakeUnitOfWork(refTest);

        await RefTestUpdateHandler.UpdateDetailsAsync(refTest.Id, "Ada", "Byron", "new@example.org",
            resendInvitation: true, unitOfWork, CancellationToken.None, Policy(), FeatureCreationTests.Access());

        Assert.Equal("new@example.org", refTest.Email);
        Assert.Equal(["clear-exports:ada@example.org", $"invitation:{refTest.Id}", "save"], unitOfWork.Log);
    }

    [Fact]
    public async Task KeepingTheEmailNeitherClearsExportsNorReinvites()
    {
        var refTest = Pending(invitationSent: true);
        var unitOfWork = new FakeUnitOfWork(refTest);

        await RefTestUpdateHandler.UpdateDetailsAsync(refTest.Id, "Ada", "Byron", "ada@example.org",
            resendInvitation: true, unitOfWork, CancellationToken.None);

        Assert.Equal(["save"], unitOfWork.Log);
    }

    [Fact]
    public async Task AMissingRefTestThrowsNotFoundWithoutSaving()
    {
        var unitOfWork = new FakeUnitOfWork();

        await Assert.ThrowsAsync<RefTestNotFoundException>(() =>
            RefTestUpdateHandler.RegenerateTokenAsync(Guid.NewGuid(), unitOfWork, CancellationToken.None));
        Assert.Empty(unitOfWork.Log);
    }

    [Theory]
    [InlineData(true, new[] { "n1", "n2" }, "by-number")]
    [InlineData(false, null, "keep")]
    [InlineData(true, null, "random")]
    public async Task ConfigurationPicksQuestionsBySpecificNumbersThenRandomThenKeepsThem(
        bool random, string[]? numbers, string expected)
    {
        var refTest = Pending();
        var titleId = Guid.NewGuid();
        var unitOfWork = new FakeUnitOfWork(refTest);

        await RefTestUpdateHandler.UpdateConfigurationAsync(refTest.Id, titleId, 2, 45, numbers, random,
            new FakeQuestions(), unitOfWork, CancellationToken.None);

        string[] expectedIds = expected switch
        {
            "by-number" => ["id-n1", "id-n2"],
            "random" => ["r1", "r2"],
            _ => ["q1", "q2"]
        };
        Assert.Equal(expectedIds, refTest.QuestionIds);
        Assert.Equal(titleId, refTest.TitleId);
        Assert.Equal(45, refTest.MaxTimeInMinutes);
        Assert.Equal(["save"], unitOfWork.Log);
    }

    [Fact]
    public async Task ExtendingTimeSavesThenPublishesAtTheProvidedTime()
    {
        var refTest = Pending();
        refTest.AcceptPrivacyNotice("v1", Now);
        refTest.Start("v1", Now);
        var unitOfWork = new FakeUnitOfWork(refTest);
        var (subscriptions, recorder) = EventRecorder.Create();

        await RefTestUpdateHandler.ExtendTimeAsync(refTest.Id, 15, subscriptions, new FixedTime(Now),
            unitOfWork, CancellationToken.None);

        Assert.Equal(45, refTest.MaxTimeInMinutes);
        Assert.Equal(["save"], unitOfWork.Log);
        Assert.Equal([refTest.Id, 45, 15, Now, CancellationToken.None], recorder.Arguments);
    }

    [Fact]
    public async Task EnablingAutomaticInvitationsSendsTheMissingInvitation()
    {
        var refTest = Pending();
        var unitOfWork = new FakeUnitOfWork(refTest);

        await RefTestUpdateHandler.UpdateNotificationSettingsAsync(refTest.Id, true, null, unitOfWork,
            CancellationToken.None, Policy(), FeatureCreationTests.Access());

        Assert.True(refTest.SendInvitationsAutomatically);
        Assert.Equal([$"invitation:{refTest.Id}", "save"], unitOfWork.Log);
    }

    [Fact]
    public async Task EnablingAutomaticResultsSendsTheMissingResults()
    {
        var refTest = Completed();
        var unitOfWork = new FakeUnitOfWork(refTest);

        await RefTestUpdateHandler.UpdateNotificationSettingsAsync(refTest.Id, null, true, unitOfWork,
            CancellationToken.None, features: FeatureCreationTests.Access());

        Assert.Equal([$"result:{refTest.Id}:a1:q2:a2", "save"], unitOfWork.Log);
    }

    [Fact]
    public async Task RegeneratingTheTokenReinvitesOnlyWhenAnInvitationWasSent()
    {
        var invited = Pending(invitationSent: true);
        var notInvited = Pending();
        var unitOfWork = new FakeUnitOfWork(invited, notInvited);

        await RefTestUpdateHandler.RegenerateTokenAsync(invited.Id, unitOfWork, CancellationToken.None, Policy(),
            FeatureCreationTests.Access());
        await RefTestUpdateHandler.RegenerateTokenAsync(notInvited.Id, unitOfWork, CancellationToken.None,
            Policy(allow: false), FeatureCreationTests.Access());

        Assert.Equal([$"invitation:{invited.Id}", "save", "save"], unitOfWork.Log);
    }

    private sealed class FakeUnitOfWork(params RefTest[] stored) : IRefTestUnitOfWork
    {
        public List<string> Log { get; } = [];
        public (InvitationIntent Intent, DateTime? Dispatch)? Invitation { get; private set; }

        public Task<IReadOnlyList<RefTest>> GetRefTestsAsync(IReadOnlyCollection<Guid> ids, CancellationToken cancellationToken) =>
            Task.FromResult<IReadOnlyList<RefTest>>([.. stored.Where(refTest => ids.Contains(refTest.Id))]);

        public Task ClearPersonalDataExportRequestsAsync(string email, CancellationToken cancellationToken)
        {
            Log.Add($"clear-exports:{email}");
            return Task.CompletedTask;
        }

        public Task StageInvitationEmailAsync(RefTest refTest, DateTime? executeAfter, CancellationToken cancellationToken,
            InvitationIntent intent = InvitationIntent.Automatic)
        {
            Invitation = (intent, executeAfter);
            Log.Add($"invitation:{refTest.Id}");
            return Task.CompletedTask;
        }

        public readonly List<ResultDeliveryIntent> Deliveries = [];
        public Task<IReadOnlyList<ResultDeliveryIntent>> GetResultDeliveriesAsync(Guid key, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<ResultDeliveryIntent>>(Deliveries.Where(i => i.CompletionKey == key).ToArray());

        public Task StageResultDeliveryAsync(ResultDeliveryIntent intent, CancellationToken cancellationToken)
        {
            var attempt = stored.Single(t => t.Id == intent.RefTestId);
            Assert.Equal(attempt.PublicationKey, intent.CompletionKey);
            Assert.Equal(PublicationContent.Score, intent.Content);
            Assert.True(intent.IsAutomatic);
            Deliveries.Add(intent);
            Log.Add($"result:{attempt.Id}:{string.Join(',', attempt.SelectedAnswerIds)}:" +
                    $"{string.Join(',', attempt.WrongQuestionIds)}:{string.Join(',', attempt.WrongAnswerIds)}");
            return Task.CompletedTask;
        }

        public Task StageResultEmailAsync(ResultEmailPayload payload, DateTime? executeAfter, CancellationToken cancellationToken)
        {
            var attempt = stored.Single(t => t.Id == payload.RefTestId);
            Assert.Equal(attempt.CompletionId, payload.CompletionId);
            Assert.Equal(attempt.CompletedAt, payload.CompletedAt);
            Log.Add($"result:{payload.RefTestId}:{string.Join(',', attempt.SelectedAnswerIds)}:" +
                    $"{string.Join(',', attempt.WrongQuestionIds)}:{string.Join(',', attempt.WrongAnswerIds)}");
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

        public Task<RefTest?> DiscardChangesAsync(RefTest refTest, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task CancelPendingJobsAsync(Guid refTestId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task CancelPendingResultEmailsAsync(Guid refTestId, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task StageApprovalNotificationAsync(ApprovalNotificationEmailPayload payload, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Task StageApprovalDecisionEmailAsync(ApprovalDecisionEmailPayload payload, CancellationToken cancellationToken) =>
            throw new NotSupportedException();

        public Action BeginJobStaging() => throw new NotSupportedException();
    }

    private sealed class FakeQuestions : IIhfRulesQuestionsService
    {
        public Task<List<string>> GetRandomQuestionIdsAsync(int count, CancellationToken cancellationToken = default) =>
            Task.FromResult<List<string>>([.. Enumerable.Range(1, count).Select(i => $"r{i}")]);

        public Task<List<string>> GetQuestionIdsByNumberAsync(List<string> numbers, CancellationToken cancellationToken = default) =>
            Task.FromResult<List<string>>([.. numbers.Select(n => $"id-{n}")]);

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

    public class EventRecorder : DispatchProxy
    {
        public object?[] Arguments { get; private set; } = [];

        public static (IRefTestSubscriptionService Service, EventRecorder Recorder) Create()
        {
            var service = DispatchProxy.Create<IRefTestSubscriptionService, EventRecorder>();
            return (service, (EventRecorder)(object)service);
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(IRefTestSubscriptionService.PublishTimeExtendedAsync))
                throw new NotSupportedException(targetMethod?.Name);
            Arguments = args ?? [];
            return Task.CompletedTask;
        }
    }

    private sealed class FixedTime(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now);
    }
}
