using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using System.Reflection;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class InvitationEmailJobHandlerTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task CorrectionReplacesEvenAnUnsentInvitationWithoutChangingItsSchedule(bool resend, bool claimed)
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var worker = db.CreateContext();
        var protection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        var (test, stale) = await CreateInvitationJobAsync(worker, protection, ct);
        if (claimed)
        {
            stale.MarkAsProcessing(TimeSpan.FromMinutes(1));
            await worker.SaveChangesAsync(ct);
        }
        var original = test.Token;
        await using var editor = db.CreateContext();
        var queue = new JobEnqueueService(editor, protection, NullLogger<JobEnqueueService>.Instance);
        const string corrected = "corrected@example.invalid";
        await RefTestUpdateHandler.UpdateDetailsAsync(test.Id, test.FirstName, test.LastName, corrected,
            resend, new EfRefTestUnitOfWork(editor, queue), ct);

        var mail = CreateEmailService(true);
        var recorder = (EmailServiceProxy)(object)mail;
        var handler = new InvitationEmailJobHandler(mail, worker, CreateSubscriptionService(), protection,
            NullLogger<InvitationEmailJobHandler>.Instance);
        await handler.HandleAsync(stale, ct);
        Assert.Empty(recorder.Recipients);
        var replacement = await worker.Jobs.SingleAsync(x => x.Status == JobStatus.Pending, ct);
        Assert.Equal(stale.ExecuteAfter, replacement.ExecuteAfter);
        await handler.HandleAsync(replacement, ct);
        Assert.Equal([corrected], recorder.Recipients);
        Assert.NotEqual(original, test.Token);
        Assert.Null(test.InvitationDispatchJobId);
    }

    [Fact]
    public async Task RejectedReplacementRollsBackCorrectionAndCancellationTogether()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var seed = db.CreateContext();
        var protection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        var (test, original) = await CreateInvitationJobAsync(seed, protection, ct);
        test.AcceptPrivacyNotice("v1");
        await seed.SaveChangesAsync(ct);
        await using var editor = db.CreateContext();
        await editor.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER reject_job BEFORE INSERT ON Jobs BEGIN SELECT RAISE(ABORT, 'fixture'); END;", ct);
        var queue = new JobEnqueueService(editor, protection, NullLogger<JobEnqueueService>.Instance);
        await Assert.ThrowsAsync<DbUpdateException>(() => RefTestUpdateHandler.UpdateDetailsAsync(
            test.Id, test.FirstName, test.LastName, "corrected@example.invalid", true,
            new EfRefTestUnitOfWork(editor, queue), ct));

        await using var verify = db.CreateContext();
        var persisted = await verify.RefTests.SingleAsync(ct);
        Assert.Equal("v1", persisted.PrivacyNoticeVersion);
        Assert.NotNull(persisted.PrivacyNoticeAcceptedAt);
        Assert.Equal(test.Token, persisted.Token);
        Assert.Equal(test.Email, persisted.Email);
        var job = await verify.Jobs.SingleAsync(ct);
        Assert.Equal(original.Id, job.Id);
        Assert.Equal(JobStatus.Pending, job.Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RotationPreservesDueTimeAndOnlyTheLastGenerationCanSend(bool automatic)
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var context = db.CreateContext();
        var protection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        var queue = new JobEnqueueService(context, protection, NullLogger<JobEnqueueService>.Instance);
        var title = RefTestTitle.Create("Fixture");
        var due = DateTime.UtcNow.AddDays(1);
        var test = RefTest.Create(title.Id, "Test", "Fixture", "test@example.invalid", 1, 30,
            ["q1"], automatic, false, scheduledAt: due);
        context.RefTestTitles.Add(title);
        context.RefTests.Add(test);
        var work = new EfRefTestUnitOfWork(context, queue);
        var origin = automatic ? DeliveryOrigin.Automatic : DeliveryOrigin.Manual;
        await work.StageInvitationEmailAsync(test, due, ct, origin);
        await context.SaveChangesAsync(ct);
        var jobs = new List<Job>();
        for (var i = 0; i < 3; i++)
        {
            var current = await context.Jobs.SingleAsync(x => x.Status == JobStatus.Pending, ct);
            jobs.Add(current);
            if (i == 1)
            {
                current.MarkAsProcessing(TimeSpan.FromMinutes(1));
                await context.SaveChangesAsync(ct);
            }
            var hash = test.Token;
            await RefTestUpdateHandler.RegenerateTokenAsync(test.Id, work, ct);
            Assert.NotEqual(hash, test.Token);
        }
        var latest = await context.Jobs.SingleAsync(x => x.Status == JobStatus.Pending, ct);
        jobs.Add(latest);
        var scheduler = new EfJobQueueStore(context, NullLogger<EfJobQueueStore>.Instance);
        Assert.Empty(await scheduler.GetReadyJobIdsAsync(due.AddTicks(-1), 3, 10, ct));
        Assert.Equal([latest.Id], await scheduler.GetReadyJobIdsAsync(due, 3, 10, ct));
        Assert.Equal(due, latest.ExecuteAfter);
        var data = JsonSerializer.Deserialize<InvitationEmailPayload>(latest.Payload, JsonSerializerOptions.Web)!;
        Assert.Equal(origin, data.Origin);
        Assert.Equal(test.Token, data.TokenHash);
        var mail = CreateEmailService(true);
        var handler = new InvitationEmailJobHandler(mail, context, CreateSubscriptionService(), protection,
            NullLogger<InvitationEmailJobHandler>.Instance);
        foreach (var job in jobs.AsEnumerable().Reverse()) await handler.HandleAsync(job, ct);
        Assert.Single(((EmailServiceProxy)(object)mail).Recipients);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task LegacyInvitationIsHeldAcrossRevocationAndSettingsChanges(bool correction, bool claimed)
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var context = db.CreateContext();
        var protection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        var queue = new JobEnqueueService(context, protection, NullLogger<JobEnqueueService>.Instance);
        var work = new EfRefTestUnitOfWork(context, queue);
        var title = RefTestTitle.Create("Fixture");
        var test = RefTest.Create(title.Id, "Test", "Fixture", "test@example.invalid", 1, 30, ["q1"], false, false);
        context.RefTestTitles.Add(title);
        context.RefTests.Add(test);
        await work.StageInvitationEmailAsync(test, null, ct, DeliveryOrigin.Legacy);
        await context.SaveChangesAsync(ct);
        var old = test.Token;
        await using var worker = db.CreateContext();
        var stale = await worker.Jobs.SingleAsync(ct);
        if (claimed)
        {
            stale.MarkAsProcessing(TimeSpan.FromMinutes(1));
            await worker.SaveChangesAsync(ct);
            context.ChangeTracker.Clear();
        }
        var changed = correction
            ? await RefTestUpdateHandler.UpdateDetailsAsync(test.Id, "Test", "Fixture", "new@example.invalid", false, work, ct)
            : await RefTestUpdateHandler.RegenerateTokenAsync(test.Id, work, ct);
        Assert.NotEqual(old, changed.Token);
        await RefTestUpdateHandler.UpdateNotificationSettingsAsync(test.Id, true, null, work, ct);
        await using var verify = db.CreateContext();
        var held = await verify.Jobs.SingleAsync(ct);
        Assert.Equal(JobStatus.Failed, held.Status);
        Assert.Equal("Legacy delivery needs review", held.ErrorMessage);
        var mail = CreateEmailService(true);
        var handler = new InvitationEmailJobHandler(mail, worker, CreateSubscriptionService(), protection,
            NullLogger<InvitationEmailJobHandler>.Instance);
        await handler.HandleAsync(stale, ct);
        Assert.Empty(((EmailServiceProxy)(object)mail).Recipients);
        Assert.Single((await RefTestEmailHandler.SendInvitationsAsync([test.Id], work, ct)).Sent);
        await handler.HandleAsync(await worker.Jobs.SingleAsync(j => j.Status == JobStatus.Pending, ct), ct);
        Assert.Single(((EmailServiceProxy)(object)mail).Recipients);
    }

    [Fact]
    public async Task SupersededWorkerCannotCompleteAnotherWorkersClaim()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var worker = db.CreateContext();
        var protection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        var (_, stale) = await CreateInvitationJobAsync(worker, protection, ct);
        stale.MarkAsProcessing(TimeSpan.FromMinutes(1), DateTime.UtcNow.AddMinutes(-2));
        await worker.SaveChangesAsync(ct);
        await using var next = db.CreateContext();
        var claimed = await next.Jobs.SingleAsync(ct);
        claimed.MarkAsProcessing(TimeSpan.FromMinutes(1));
        await next.SaveChangesAsync(ct);

        var mail = CreateEmailService(true);
        var handler = new InvitationEmailJobHandler(mail, worker, CreateSubscriptionService(), protection,
            NullLogger<InvitationEmailJobHandler>.Instance);
        await handler.HandleAsync(stale, ct);
        stale.MarkAsCompleted();
        await worker.SaveChangesAsync(ct);
        Assert.Empty(((EmailServiceProxy)(object)mail).Recipients);
        Assert.Equal(JobStatus.Processing, (await next.Jobs.AsNoTracking().SingleAsync(ct)).Status);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DisablingAfterClaimPreservesManualIntentOnly(bool manual)
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var worker = db.CreateContext();
        var protection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        var (test, old) = await CreateInvitationJobAsync(worker, protection, ct);
        var queue = new JobEnqueueService(worker, protection, NullLogger<JobEnqueueService>.Instance);
        if (manual)
            await RefTestEmailHandler.SendInvitationsAsync([test.Id], new EfRefTestUnitOfWork(worker, queue), ct);
        old.MarkAsProcessing(TimeSpan.FromMinutes(1));
        await worker.SaveChangesAsync(ct);
        await using var editor = db.CreateContext();
        await RefTestUpdateHandler.UpdateNotificationSettingsAsync(test.Id, false, null,
            new EfRefTestUnitOfWork(editor, queue), ct);
        var mail = CreateEmailService(true);
        var handler = new InvitationEmailJobHandler(mail, worker, CreateSubscriptionService(), protection,
            NullLogger<InvitationEmailJobHandler>.Instance);
        await handler.HandleAsync(old, ct);
        foreach (var job in await worker.Jobs.Where(x => x.Status == JobStatus.Pending).ToListAsync(ct))
            await handler.HandleAsync(job, ct);
        Assert.Equal(manual ? 1 : 0, ((EmailServiceProxy)(object)mail).Recipients.Count);
    }

    [Fact]
    public async Task FailedAcceptanceCommitKeepsReservationEvenAfterAnotherSave()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var context = database.CreateContext();
        var protection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        var (_, job) = await CreateInvitationJobAsync(context, protection, ct);
        var handler = new InvitationEmailJobHandler(CreateEmailService(true), context,
            CreateSubscriptionService(), protection, NullLogger<InvitationEmailJobHandler>.Instance);
        await context.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER reject_commit BEFORE UPDATE ON Jobs WHEN NEW.Status = 'Completed' BEGIN SELECT RAISE(ABORT, 'fixture'); END;", ct);
        await Assert.ThrowsAsync<DbUpdateException>(() => handler.HandleAsync(job, ct));
        await context.SaveChangesAsync(ct);

        await using var verify = database.CreateContext();
        var test = await verify.RefTests.SingleAsync(ct);
        Assert.Equal(job.Id, test.InvitationDispatchJobId);
        Assert.Null(test.InvitationSentAt);
        Assert.Equal(JobStatus.Pending, (await verify.Jobs.SingleAsync(ct)).Status);
    }

    [Fact]
    public async Task MarksInvitationSentOnlyAfterProviderAcceptance()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var context = database.CreateContext();
        var tokenProtection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        var (refTest, job) = await CreateInvitationJobAsync(context, tokenProtection, ct);
        var emailService = CreateEmailService(wasAccepted: true);
        var handler = new InvitationEmailJobHandler(
            emailService,
            context,
            CreateSubscriptionService(),
            tokenProtection,
            NullLogger<InvitationEmailJobHandler>.Instance);

        await handler.HandleAsync(job, ct);

        Assert.NotNull(refTest.InvitationSentAt);
        await using var verify = database.CreateContext();
        var persisted = await verify.Jobs.SingleAsync(ct);
        Assert.Equal(JobStatus.Completed, persisted.Status);
        Assert.Equal(refTest.InvitationSentAt, persisted.CompletedAt);
        Assert.Null((await verify.RefTests.SingleAsync(ct)).InvitationDispatchJobId);
        var queueStore = new EfJobQueueStore(verify, NullLogger<EfJobQueueStore>.Instance);
        Assert.Null(await queueStore.ClaimJobAsync(job.Id, 3, TimeSpan.FromMinutes(1), ct));
        await handler.HandleAsync(job, ct);
        Assert.Equal(JobStatus.Completed, job.Status);
    }

    [Fact]
    public async Task RejectedInvitationRemainsUnsentAndCanBeRetried()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var context = database.CreateContext();
        var tokenProtection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        var (refTest, job) = await CreateInvitationJobAsync(context, tokenProtection, ct);
        var handler = new InvitationEmailJobHandler(
            CreateEmailService(wasAccepted: false),
            context,
            CreateSubscriptionService(),
            tokenProtection,
            NullLogger<InvitationEmailJobHandler>.Instance);

        await Assert.ThrowsAsync<EmailException>(() => handler.HandleAsync(job, ct));

        Assert.Null(refTest.InvitationSentAt);
        Assert.Equal(JobStatus.Pending, job.Status);
        Assert.Null(refTest.InvitationDispatchJobId);
    }

    [Fact]
    public async Task SubmissionExceptionLeavesInvitationUnsent()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var context = database.CreateContext();
        var tokenProtection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        var (refTest, job) = await CreateInvitationJobAsync(context, tokenProtection, ct);
        var handler = new InvitationEmailJobHandler(
            CreateEmailService(wasAccepted: false, new HttpRequestException("provider request failed")),
            context,
            CreateSubscriptionService(),
            tokenProtection,
            NullLogger<InvitationEmailJobHandler>.Instance);

        await Assert.ThrowsAsync<HttpRequestException>(() => handler.HandleAsync(job, ct));
        await using var editor = database.CreateContext();
        var current = await editor.RefTests.SingleAsync(ct);
        Assert.Equal(job.Id, current.InvitationDispatchJobId);
        Assert.Throws<InvalidRefTestStatusException>(() =>
            current.UpdateBasicDetails(current.FirstName, current.LastName, "corrected@example.invalid"));

        Assert.Null(refTest.InvitationSentAt);
    }

    [Fact]
    public async Task SkipsInvitationWhenTheTokenHasBeenRotated()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var context = database.CreateContext();

        var title = RefTestTitle.Create("Season opener");
        context.RefTestTitles.Add(title);
        await context.SaveChangesAsync(ct);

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
        var staleToken = refTest.GetIssuedToken();
        refTest.RegenerateToken();
        var tokenProtection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        refTest.StoreProtectedInvitationToken(tokenProtection.Protect(refTest.GetIssuedToken()));

        var payload = new InvitationEmailPayload(
            refTest.Id,
            refTest.FullName,
            refTest.Email,
            RefTest.HashToken(staleToken),
            refTest.NumberOfQuestions,
            refTest.MaxTimeInMinutes);
        var job = Job.Create(JobType.InvitationEmail, JsonSerializer.Serialize(payload));
        context.RefTests.Add(refTest);
        context.Jobs.Add(job);
        await context.SaveChangesAsync(ct);

        var handler = new InvitationEmailJobHandler(
            null!,
            context,
            null!,
            tokenProtection,
            NullLogger<InvitationEmailJobHandler>.Instance);

        await handler.HandleAsync(job, ct);

        Assert.Null(refTest.InvitationSentAt);
        Assert.NotNull(refTest.ProtectedInvitationToken);
    }

    internal static async Task<(RefTest RefTest, Job Job)> CreateInvitationJobAsync(
        RefTestManagementContext context,
        RefTestInvitationTokenProtection tokenProtection,
        CancellationToken cancellationToken)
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
        var token = refTest.GetIssuedToken();
        refTest.StoreProtectedInvitationToken(tokenProtection.Protect(token));
        var payload = new InvitationEmailPayload(
            refTest.Id,
            refTest.FullName,
            refTest.Email,
            RefTest.HashToken(token),
            refTest.NumberOfQuestions,
            refTest.MaxTimeInMinutes, DeliveryOrigin.Automatic);
        var job = Job.Create(JobType.InvitationEmail, JsonSerializer.Serialize(payload));
        context.RefTests.Add(refTest);
        context.Jobs.Add(job);
        await context.SaveChangesAsync(cancellationToken);
        return (refTest, job);
    }

    private static IEmailService CreateEmailService(bool wasAccepted, Exception? failure = null)
    {
        var emailService = DispatchProxy.Create<IEmailService, EmailServiceProxy>();
        var proxy = (EmailServiceProxy)(object)emailService;
        proxy.WasAccepted = wasAccepted;
        proxy.Failure = failure;
        return emailService;
    }

    private static IRefTestSubscriptionService CreateSubscriptionService() =>
        DispatchProxy.Create<IRefTestSubscriptionService, NoOpSubscriptionProxy>();

    public class EmailServiceProxy : DispatchProxy
    {
        public List<string> Recipients { get; } = [];
        public bool WasAccepted { get; set; }
        public Exception? Failure { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(IEmailService.SendRefTestInvitationAsync))
                throw new NotSupportedException();

            return SendAsync(args!);
        }

        private async Task<bool> SendAsync(object?[] args)
        {
            var check = (Func<CancellationToken, Task<bool>>)args[^2]!;
            if (!await check((CancellationToken)args[^1]!)) return false;
            Recipients.Add((string)args![2]!);
            if (Failure is not null)
                throw Failure;

            return WasAccepted;
        }
    }

    public class NoOpSubscriptionProxy : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => Task.CompletedTask;
    }
}
