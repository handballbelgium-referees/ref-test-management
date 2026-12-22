using System.Reflection;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Microsoft.AspNetCore.DataProtection;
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
    [InlineData(true, 30, 5)]
    [InlineData(false, 5, 30)]
    [InlineData(false, 0, 20)]
    public async Task DisablingRetiresAutomaticWorkAndReenableKeepsTheOriginalDelay(
        bool claimed, int originalDelay, int configuredDelay)
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var worker = db.CreateContext();
        var (test, old) = await CreateResultJobAsync(worker, ct, originalDelay);
        if (claimed)
        {
            old.MarkAsProcessing(TimeSpan.FromMinutes(1));
            await worker.SaveChangesAsync(ct);
        }
        await using var editor = db.CreateContext();
        var queue = new JobEnqueueService(editor, new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider()),
            NullLogger<JobEnqueueService>.Instance);
        var work = new EfRefTestUnitOfWork(editor, queue);
        foreach (var enabled in new[] { false, true, false, true })
        {
            editor.ChangeTracker.Clear();
            await RefTestUpdateHandler.UpdateNotificationSettingsAsync(test.Id, null, enabled, work, ct, configuredDelay);
        }

        await CreateHandler(worker, false).HandleAsync(old, ct);
        Assert.Null(test.ResultsSentAt);
        var pending = await editor.Jobs.SingleAsync(x => x.Status == JobStatus.Pending, ct);
        Assert.Equal(test.CompletedAt!.Value.AddMinutes(originalDelay), pending.ExecuteAfter);
        var scheduler = new EfJobQueueStore(editor, NullLogger<EfJobQueueStore>.Instance);
        Assert.Empty(await scheduler.GetReadyJobIdsAsync(pending.ExecuteAfter.AddTicks(-1), 3, 10, ct));
        Assert.Equal([pending.Id], await scheduler.GetReadyJobIdsAsync(pending.ExecuteAfter, 3, 10, ct));
        // A reset invalidates even a job that survived cancellation.
        await worker.Entry(test).ReloadAsync(ct);
        Assert.Equal(pending.ExecuteAfter, test.AutomaticResultDueAt);
        Assert.Equal(DateTimeKind.Utc, test.AutomaticResultDueAt!.Value.Kind);
        test.SoftReset();
        Assert.Null(test.AutomaticResultDueAt);
        Assert.False(test.ResultScheduleKnown);
        await worker.SaveChangesAsync(ct);
        await CreateHandler(worker, false).HandleAsync(pending, ct);
        Assert.Null(test.ResultsSentAt);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task UnknownOrConflictingOldScheduleRequiresReview(bool conflicting)
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var editor = db.CreateContext();
        var (test, first) = await CreateResultJobAsync(editor, ct, 30);
        if (conflicting)
            editor.Jobs.Add(Job.Create(JobType.ResultEmail, first.Payload,
                first.ExecuteAfter.AddMinutes(-25), refTestId: test.Id));
        else
            first.Cancel("Disabled before upgrade");
        await editor.SaveChangesAsync(ct);
        var queue = new JobEnqueueService(editor, new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider()),
            NullLogger<JobEnqueueService>.Instance);
        var work = new EfRefTestUnitOfWork(editor, queue);
        foreach (var enabled in new[] { false, true })
            await RefTestUpdateHandler.UpdateNotificationSettingsAsync(test.Id, null, enabled, work, ct, 5);
        await using var verify = db.CreateContext();
        Assert.False((await verify.RefTests.SingleAsync(ct)).ResultScheduleKnown);
        Assert.All(await verify.Jobs.ToListAsync(ct), job =>
            Assert.Equal(conflicting ? JobStatus.Failed : JobStatus.Cancelled, job.Status));
    }

    [Fact]
    public async Task ManualResultReplacesDelayedAutomaticWorkAndSurvivesDisable()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var editor = db.CreateContext();
        var (test, automatic) = await CreateResultJobAsync(editor, ct);
        var queue = new JobEnqueueService(editor, new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider()),
            NullLogger<JobEnqueueService>.Instance);
        var work = new EfRefTestUnitOfWork(editor, queue);
        var outcome = await RefTestEmailHandler.SendResultsAsync([test.Id], work, ct);
        Assert.Single(outcome.Sent);
        Assert.Equal(JobStatus.Cancelled, automatic.Status);
        await RefTestUpdateHandler.UpdateNotificationSettingsAsync(test.Id, null, false, work, ct);
        var job = await editor.Jobs.SingleAsync(x => x.Status == JobStatus.Pending, ct);
        await CreateHandler(editor, true).HandleAsync(job, ct);
        Assert.NotNull(test.ResultsSentAt);
        // A crash between recording acceptance and acknowledging the job must not resend.
        await CreateHandler(editor, false).HandleAsync(job, ct);
        Assert.NotNull(test.ResultsSentAt);
    }

    [Fact]
    public async Task FailedAcceptanceCommitKeepsReservationEvenAfterAnotherSave()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var context = database.CreateContext();
        var (_, job) = await CreateResultJobAsync(context, ct);
        var handler = CreateHandler(context, true);
        await context.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER reject_commit BEFORE UPDATE ON Jobs WHEN NEW.Status = 'Completed' BEGIN SELECT RAISE(ABORT, 'fixture'); END;", ct);
        await Assert.ThrowsAsync<DbUpdateException>(() => handler.HandleAsync(job, ct));
        await context.SaveChangesAsync(ct);

        await using var verify = database.CreateContext();
        var test = await verify.RefTests.SingleAsync(ct);
        Assert.Equal(job.Id, test.InvitationDispatchJobId);
        Assert.Null(test.ResultsSentAt);
        Assert.Equal(JobStatus.Pending, (await verify.Jobs.SingleAsync(ct)).Status);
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
        await using var verify = database.CreateContext();
        var persisted = await verify.Jobs.SingleAsync(cancellationToken);
        Assert.Equal(JobStatus.Completed, persisted.Status);
        Assert.Equal(refTest.ResultsSentAt, persisted.CompletedAt);
        Assert.Null((await verify.RefTests.SingleAsync(cancellationToken)).InvitationDispatchJobId);
        var queueStore = new EfJobQueueStore(verify, NullLogger<EfJobQueueStore>.Instance);
        Assert.Null(await queueStore.ClaimJobAsync(job.Id, 3, TimeSpan.FromMinutes(1), cancellationToken));
        await handler.HandleAsync(job, cancellationToken);
        Assert.Equal(JobStatus.Completed, job.Status);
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
        Assert.Equal(JobStatus.Pending, job.Status);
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

        await Assert.ThrowsAsync<HttpRequestException>(() => handler.HandleAsync(job, cancellationToken));

        Assert.Null(refTest.ResultsSentAt);
    }

    private static ResultEmailJobHandler CreateHandler(
        RefTestManagementContext context,
        bool wasAccepted,
        Exception? failure = null)
    {
        var emailService = DispatchProxy.Create<IEmailService, EmailServiceProxy>();
        var emailProxy = (EmailServiceProxy)(object)emailService;
        emailProxy.WasAccepted = wasAccepted;
        emailProxy.Failure = failure;

        return new ResultEmailJobHandler(
            emailService,
            DispatchProxy.Create<IIhfRulesQuestionsService, QuestionServiceProxy>(),
            context,
            DispatchProxy.Create<IRefTestSubscriptionService, NoOpSubscriptionProxy>(),
            NullLogger<ResultEmailJobHandler>.Instance);
    }

    internal static async Task<(RefTest RefTest, Job Job)> CreateResultJobAsync(
        RefTestManagementContext context,
        CancellationToken cancellationToken, int originalDelay = 0)
    {
        var title = RefTestTitle.Create("Season opener");
        context.RefTestTitles.Add(title);
        await context.SaveChangesAsync(cancellationToken);

        var refTest = RefTest.Create(
            title.Id,
            "Ada",
            "Lovelace",
            "ada@example.org",
            numberOfQuestions: 1,
            maxTimeInMinutes: 30,
            questionIds: ["q1"],
            sendInvitationAutomatically: true,
            sendResultsAutomatically: true);
        refTest.AcceptPrivacyNotice("v1");
        refTest.Start("v1");
        refTest.Complete(1, 1, 1, 100, ["a1"], [], []);
        var payload = ResultEmailPayloadFactory.For(refTest);
        var job = Job.Create(JobType.ResultEmail, JsonSerializer.Serialize(payload),
            refTest.CompletedAt!.Value.AddMinutes(originalDelay), refTestId: refTest.Id);
        context.RefTests.Add(refTest);
        context.Jobs.Add(job);
        await context.SaveChangesAsync(cancellationToken);
        return (refTest, job);
    }

    public class EmailServiceProxy : DispatchProxy
    {
        public bool WasAccepted { get; set; }
        public Exception? Failure { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(IEmailService.SendRefTestResultsAsync))
                throw new NotSupportedException();

            return SendAsync(args!);
        }

        private async Task<bool> SendAsync(object?[] args)
        {
            var check = (Func<CancellationToken, Task<bool>>)args[^2]!;
            if (!await check((CancellationToken)args[^1]!)) return false;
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

            return Task.FromResult(new List<Question>());
        }
    }

    public class NoOpSubscriptionProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Task.CompletedTask;
    }
}
