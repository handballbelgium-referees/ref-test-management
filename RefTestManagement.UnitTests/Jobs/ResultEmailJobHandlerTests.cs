using System.Reflection;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Microsoft.EntityFrameworkCore;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ResultEmailJobHandlerTests
{
    [Theory]
    [InlineData("en")]
    [InlineData("nl")]
    [InlineData("fr")]
    [InlineData("de")]
    public async Task EmailsAndIndividualPdfsUseTheRecordedOutcomeInEachLanguage(string language)
    {
        QuestPDF.Settings.License = QuestPDF.Infrastructure.LicenseType.Community;
        var translations = new TranslationService();
        var labels = translations.GetEmailResultsTranslations(language);
        var email = new EmailTemplateService(new EmptyLogo());
        var pdf = new RefTestResultsPdfService(new EmptyLogo(), translations);
        foreach (var (outcome, key, threshold, points) in new[]
        {
            (ScoringOutcome.Passed, "scoringPassed", 75, 3),
            (ScoringOutcome.Failed, "scoringFailed", 85, 3),
            (ScoringOutcome.Failed, "scoringFailed", 0, -1),
            (ScoringOutcome.PolicyUnknown, "scoringUnknown", 0, 0)
        })
        {
            var policy = outcome == ScoringOutcome.PolicyUnknown ? null : RefTestScoringPolicy.Confirm(
                new() { PassingPercentage = threshold, NegativeScore = true }, DateTime.UnixEpoch);
            var html = await email.BuildCompleteResultsEmailAsync([new("", labels, language)], "Fixture", 0,
                points, 1, 4, points * 25, outcome, policy, language);
            Assert.Contains(labels[key], html);
            Assert.DoesNotContain("80%", html);
            if (policy is not null)
                Assert.Contains($"{threshold} %", html);
            else
                Assert.DoesNotContain(labels["scoringThreshold"], html);
            var bytes = await pdf.GenerateRefTestResultsPdfAsync("Fixture", language, 0, points, 1, 4,
                points * 25, [], [], [], [], TestContext.Current.CancellationToken, outcome, policy);
            Assert.Equal("%PDF"u8.ToArray(), bytes[..4]);
        }
    }

    private sealed class EmptyLogo : ILogoService
    {
        public Task<byte[]?> GetLogoBytesAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<byte[]?>(null);
        public Task<string> GetLogoAsBase64Async(CancellationToken cancellationToken = default) =>
            Task.FromResult(string.Empty);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ObsoleteJobsCannotMailAVerdictForANewerOrWithdrawnAttempt(bool withdrawal)
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        // A reset is legal only before release. Simulate a stray intent bound to that original grade.
        var (attempt, job) = await CreateResultJobAsync(db, ct, publish: withdrawal);
        Assert.DoesNotContain(attempt.Email, job.Payload);
        Assert.DoesNotContain(attempt.FullName, job.Payload);
        Assert.DoesNotContain("SelectedAnswerIds", job.Payload);
        if (withdrawal)
            attempt.Anonymize();
        else
        {
            attempt.SoftReset();
            attempt.AcceptPrivacyNotice("v1");
            attempt.Start("v1");
            attempt.Complete(1, 3, 4, 75, [], [], []);
        }
        await db.SaveChangesAsync(ct);
        await CreateHandler(db, true, new InvalidOperationException("Stale delivery")).HandleAsync(job, ct);
        Assert.Null(attempt.ResultsSentAt);
    }

    [Fact]
    public async Task WithdrawalDuringRenderingStopsTheFinalHandoff()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var (attempt, job) = await CreateResultJobAsync(db, ct);
        var invoked = false;
        var handler = CreateHandler(db, true, beforeSend: async check =>
        {
            await using var other = database.CreateContext();
            (await other.RefTests.SingleAsync(ct)).Anonymize();
            await other.SaveChangesAsync(ct);
            invoked = true;
            return await check(ct);
        });
        await handler.HandleAsync(job, ct);
        Assert.True(invoked);
        Assert.Null(attempt.ResultsSentAt);
        Assert.Null((await db.RefTests.AsNoTracking().SingleAsync(ct)).ResultsSentAt);
    }

    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task ExpiredClaimDuringRenderingCannotAcknowledgeAnUnsentDelivery()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var clock = new Clock();
        var (attempt, job) = await CreateResultJobAsync(db, ct, now: clock.Now.UtcDateTime);
        var handler = CreateHandler(db, true, beforeSend: check =>
        {
            clock.Now = clock.Now.AddMinutes(1);
            return check(ct);
        }, clock: clock);
        await Assert.ThrowsAsync<InvalidOperationException>(() => handler.HandleAsync(job, ct));
        Assert.Equal(DateTimeOffset.UnixEpoch.AddMinutes(1), clock.Now);
        Assert.Null(attempt.ResultsSentAt);
        Assert.Equal(JobStatus.Processing, job.Status);
    }

    [Fact]
    public async Task UnversionedPayloadDoesNotProveACompletion()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var (attempt, _) = await CreateResultJobAsync(db, ct);
        var job = Job.Create(JobType.ResultEmail, JsonSerializer.Serialize(new { RefTestId = attempt.Id, Passed = true }));
        await Assert.ThrowsAsync<UnboundResultPayloadException>(() => CreateHandler(db, true).HandleAsync(job, ct));
        Assert.Null(attempt.ResultsSentAt);
    }

    [Fact]
    public async Task PlanningPayloadCannotImpersonateAnIntentBoundDelivery()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var (attempt, dispatch) = await CreateResultJobAsync(db, ct);
        var binding = JobPayload.Deserialize<ResultEmailPayload>(dispatch, NullLogger.Instance);
        var plan = ResultEmailPayload.Plan(attempt.Id, attempt.CompletionId!.Value, PublicationContent.FullReview);
        foreach (var malformed in new[]
        {
            plan with { IntentId = binding.IntentId }, plan with { CompletionId = null },
            plan with { Content = PublicationContent.None }, plan with { Percentage = 75 }
        })
        {
            var job = Job.Create(JobType.ResultEmail, JsonSerializer.Serialize(malformed), refTestId: attempt.Id);
            job.MarkAsProcessing(TimeSpan.FromMinutes(1));
            db.Jobs.Add(job);
            await db.SaveChangesAsync(ct);
            await Assert.ThrowsAsync<UnboundResultPayloadException>(() => CreateHandler(db, true).HandleAsync(job, ct));
        }
        Assert.Null(attempt.ResultsSentAt);
        Assert.Equal(ResultDeliveryStatus.Queued, (await db.ResultDeliveryIntents.SingleAsync(ct)).Status);
    }

    [Fact]
    public async Task MarksResultsSentOnlyAfterProviderAcceptance()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var context = database.CreateContext();
        var (refTest, job) = await CreateResultJobAsync(context, cancellationToken);
        var handler = CreateHandler(context, wasAccepted: true);

        await handler.HandleAsync(job, cancellationToken);

        Assert.NotNull(refTest.ResultsSentAt);
        var intent = await context.ResultDeliveryIntents.AsNoTracking().SingleAsync(cancellationToken);
        Assert.Equal(ResultDeliveryStatus.Accepted, intent.Status);
        Assert.Equal(intent.AcceptedAtUtc, refTest.ResultsSentAt);
    }

    [Fact]
    public async Task RejectedResultsRemainUnsentAndCanBeRetried()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var context = database.CreateContext();
        var (refTest, job) = await CreateResultJobAsync(context, cancellationToken);
        var handler = CreateHandler(context, wasAccepted: false);

        await Assert.ThrowsAsync<EmailException>(() => handler.HandleAsync(job, cancellationToken));

        Assert.Null(refTest.ResultsSentAt);
        Assert.Equal(ResultDeliveryStatus.Queued,
            (await context.ResultDeliveryIntents.AsNoTracking().SingleAsync(cancellationToken)).Status);
        await CreateHandler(context, wasAccepted: true).HandleAsync(job, cancellationToken);
        Assert.NotNull(refTest.ResultsSentAt);
    }

    [Fact]
    public async Task SubmissionExceptionLeavesResultsUnsent()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var context = database.CreateContext();
        var (refTest, job) = await CreateResultJobAsync(context, cancellationToken);
        var handler = CreateHandler(
            context,
            wasAccepted: false,
            new HttpRequestException("provider request failed"));

        await Assert.ThrowsAsync<JobPayloadException>(() => handler.HandleAsync(job, cancellationToken));

        Assert.Null(refTest.ResultsSentAt);
        Assert.Equal(ResultDeliveryStatus.Reconciliation,
            (await context.ResultDeliveryIntents.AsNoTracking().SingleAsync(cancellationToken)).Status);
    }

    private static ResultEmailJobHandler CreateHandler(
        RefTestManagementContext context,
        bool wasAccepted,
        Exception? failure = null, Func<Func<CancellationToken, Task<bool>>, Task<bool>>? beforeSend = null,
        TimeProvider? clock = null)
    {
        var emailService = DispatchProxy.Create<IEmailService, EmailServiceProxy>();
        var emailProxy = (EmailServiceProxy)(object)emailService;
        emailProxy.WasAccepted = wasAccepted;
        emailProxy.BeforeSend = beforeSend;
        emailProxy.Failure = failure;

        return new ResultEmailJobHandler(
            emailService,
            DispatchProxy.Create<IIhfRulesQuestionsService, QuestionServiceProxy>(),
            context,
            DispatchProxy.Create<IRefTestSubscriptionService, NoOpSubscriptionProxy>(),
            NullLogger<ResultEmailJobHandler>.Instance, clock, features: FeatureCreationTests.Access());
    }

    private static async Task<(RefTest RefTest, Job Job)> CreateResultJobAsync(
        RefTestManagementContext context,
        CancellationToken cancellationToken, bool publish = true, DateTime? now = null)
    {
        var title = RefTestTitle.Create("Season opener");
        context.RefTestTitles.Add(title);
        await context.SaveChangesAsync(cancellationToken);

        var at = now ?? DateTime.UtcNow;
        var refTest = RefTest.Create(
            title.Id,
            "Ada",
            "Lovelace",
            "ada@example.org",
            numberOfQuestions: 1,
            maxTimeInMinutes: 30,
            questionIds: ["q1"],
            sendInvitationAutomatically: true,
            sendResultsAutomatically: true,
            now: at, scoringPolicy: RefTestScoringPolicy.Confirm(new() { PassingPercentage = 75 }, at));
        refTest.FreezePublication(RefTestPublicationDefaults.Freeze(false, at));
        refTest.AcceptPrivacyNotice("v1", at);
        refTest.Start("v1", at);
        refTest.Complete(1, 3, 4, 75, [], [], [], now: at);
        var key = refTest.CompletionId!.Value;
        if (publish)
            refTest.ApplyPublication(new(key, new(at, PublicationTrigger.Completion, null),
                new(at, PublicationTrigger.Manual, null)));
        var intent = new ResultDeliveryIntent(refTest.Id, key, PublicationContent.FullReview, at, at);
        context.ResultDeliveryIntents.Add(intent);
        var payload = ResultEmailPayloadFactory.For(intent);
        var job = Job.Create(JobType.ResultEmail, JsonSerializer.Serialize(payload), now: at, refTestId: refTest.Id);
        job.MarkAsProcessing(TimeSpan.FromMinutes(1), at);
        context.RefTests.Add(refTest);
        context.Jobs.Add(job);
        await context.SaveChangesAsync(cancellationToken);
        return (refTest, job);
    }

    public class EmailServiceProxy : DispatchProxy
    {
        public bool WasAccepted { get; set; }
        public Func<Func<CancellationToken, Task<bool>>, Task<bool>>? BeforeSend { get; set; }
        public Exception? Failure { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(IEmailService.SendRefTestResultsAsync))
                throw new NotSupportedException();

            Assert.Equal(ScoringOutcome.Passed, args![^3]);
            Assert.Equal(75, Assert.IsType<ScoringPolicy>(args[^2]).Rules.PassingPercentage);
            var check = Assert.IsType<Func<CancellationToken, Task<bool>>>(args[^1]);
            return SubmitAsync(check);
        }

        private async Task<bool> SubmitAsync(Func<CancellationToken, Task<bool>> check)
        {
            if (!await (BeforeSend?.Invoke(check) ?? check(TestContext.Current.CancellationToken)))
                return false;
            if (Failure is not null)
                throw Failure;
            return WasAccepted;
        }
    }

    public class QuestionServiceProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(IIhfRulesQuestionsService.GetQuestionsByIdAsync))
                throw new NotSupportedException();

            var phrase = new Dictionary<string, string> { ["en"] = "Example" };
            return Task.FromResult(new List<Question> { new("q1", phrase,
                [.. Enumerable.Range(1, 4).Select(n => new Answer($"a{n}", phrase) { IsCorrect = true })]) });
        }
    }

    public class NoOpSubscriptionProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Task.CompletedTask;
    }
}
