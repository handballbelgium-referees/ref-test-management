using System.Text.Json;
using Handball.Belgium.RefTestManagement.Hosting.BackgroundServices;
using Handball.Belgium.RefTestManagement.Hosting.BackgroundServices.JobHandlers;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Auth0.Services;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ApprovalNotificationEmailJobHandlerTests
{
    [Fact]
    public async Task SendsNotificationsOnlyToApproversWithPermissionOnConfiguredAudience()
    {
        using var provider = Auth0ManagementTestServices.CreateProvider();
        using var database = SqliteTestDatabase.Create();
        await using var context = database.CreateContext();
        var attempt = await SeedPendingAsync(context);
        var emailService = new RecordingEmailService();
        var handler = new ApprovalNotificationEmailJobHandler(
            provider.GetRequiredService<IAuth0ManagementService>(),
            emailService,
            new EmailConfiguration { BaseUrl = "https://ref-test.example" },
            context,
            new RefTestExpirationConfiguration(),
            NullLogger<ApprovalNotificationEmailJobHandler>.Instance,
            FeatureCreationTests.Access(), FeatureDeliveryTests.Receipts(database));
        var payload = new ApprovalNotificationEmailPayload(
            "Test Creator",
            "creator@example.org",
            "Season",
            [new ApprovalNotificationRefTestItem(
                attempt.Id,
                "Ref",
                "Test",
                "participant@example.org",
                ScheduledAt: null)]);
        // Older queue formats may contain an obsolete destination. Only dispatch-time state counts.
        var legacy = JsonSerializer.SerializeToNode(payload)!.AsObject();
        legacy["BaseUrl"] = "https://obsolete.example.invalid";
        legacy["ReviewUrl"] = "https://other.example.invalid/ref-tests";
        var job = Job.Create(JobType.ApprovalNotificationEmail, legacy.ToJsonString());
        job.MarkAsProcessing(TimeSpan.FromMinutes(5));
        context.Jobs.Add(job);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        // The worker still tracks the old row. A separate request changed its schedule after enqueue.
        var opens = new DateTime(2026, 10, 25, 0, 30, 0, DateTimeKind.Utc);
        await using (var edit = database.CreateContext())
        {
            var current = await edit.RefTests.FindAsync([attempt.Id], TestContext.Current.CancellationToken);
            Assert.NotNull(current);
            current.ReplaceSchedule(new RefTestSchedule(InvitationMode.Disabled, null,
                opens, opens.AddHours(2), "Europe/Brussels"));
            await edit.SaveChangesAsync(TestContext.Current.CancellationToken);
        }

        await handler.HandleAsync(job, TestContext.Current.CancellationToken);

        Assert.True(emailService.CallerOrigin == "https://ref-test.example");
        var row = Assert.Single(emailService.Rows);
        Assert.Equal(attempt.FullName, row.FullName);
        Assert.Equal(attempt.Email, row.Email);
        Assert.Equal(new RefTestWindow(opens, opens.AddHours(2), "Europe/Brussels"), row.Window);
        Assert.Equal(
            ExpectedApproverEmails.OrderBy(email => email, StringComparer.Ordinal),
            emailService.Recipients.OrderBy(email => email, StringComparer.Ordinal));
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 1)]
    public async Task WithdrawalDuringFirstNotificationStopsTheRemainingApprovers(bool beforeHandoff, int accepted)
    {
        using var provider = Auth0ManagementTestServices.CreateProvider();
        using var database = SqliteTestDatabase.Create();
        await using var context = database.CreateContext();
        var attempt = await SeedPendingAsync(context);
        async Task WithdrawAsync(CancellationToken cancellationToken)
        {
            await using var withdrawal = database.CreateContext();
            var current = await withdrawal.RefTests.FindAsync([attempt.Id], cancellationToken);
            Assert.NotNull(current);
            current.Anonymize();
            await withdrawal.SaveChangesAsync(cancellationToken);
        }
        var emailService = new RecordingEmailService
        {
            BeforeNotification = beforeHandoff ? WithdrawAsync : null,
            AfterNotification = beforeHandoff ? null : WithdrawAsync
        };
        var handler = new ApprovalNotificationEmailJobHandler(
            provider.GetRequiredService<IAuth0ManagementService>(),
            emailService,
            new EmailConfiguration { BaseUrl = "https://ref-test.example" },
            context,
            new RefTestExpirationConfiguration(),
            NullLogger<ApprovalNotificationEmailJobHandler>.Instance,
            FeatureCreationTests.Access(), FeatureDeliveryTests.Receipts(database));
        var payload = new ApprovalNotificationEmailPayload("Creator", attempt.CreatorEmail, "Season",
            [new ApprovalNotificationRefTestItem(attempt.Id, attempt.FirstName, attempt.LastName, attempt.Email, null)]);
        var job = Job.Create(JobType.ApprovalNotificationEmail, JsonSerializer.Serialize(payload));
        job.MarkAsProcessing(TimeSpan.FromMinutes(5));
        context.Jobs.Add(job);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);

        await handler.HandleAsync(job, TestContext.Current.CancellationToken);

        Assert.Equal(accepted, emailService.Recipients.Count);
    }

    [Fact]
    public async Task DirectoryChangesDuringDeliveryRemoveApproversWithoutAddingNewOnes()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var attempt = await SeedPendingAsync(db);
        var directory = new Approvers
        {
            Current = [new("One", "one@example.invalid"), new("Two", "two@example.invalid"),
                new("Three", "three@example.invalid")]
        };
        var email = new RecordingEmailService
        {
            AfterNotification = _ =>
            {
                directory.Current = [new("One", "one@example.invalid"), new("Three", "three@example.invalid"),
                    new("Four", "four@example.invalid")];
                return Task.CompletedTask;
            }
        };
        var handler = new ApprovalNotificationEmailJobHandler(
            directory, email, new EmailConfiguration { BaseUrl = "https://ref-test.example" },
            db, new RefTestExpirationConfiguration(), NullLogger<ApprovalNotificationEmailJobHandler>.Instance,
            FeatureCreationTests.Access(), FeatureDeliveryTests.Receipts(database));
        var payload = new ApprovalNotificationEmailPayload("Creator", attempt.CreatorEmail, "Season",
            [new ApprovalNotificationRefTestItem(attempt.Id, attempt.FirstName, attempt.LastName, attempt.Email, null)]);
        var job = Job.Create(JobType.ApprovalNotificationEmail, JsonSerializer.Serialize(payload));
        job.MarkAsProcessing(TimeSpan.FromMinutes(5));
        db.Jobs.Add(job);
        await db.SaveChangesAsync(ct);

        await handler.HandleAsync(job, ct);
        Assert.Equal("one@example.invalid", Assert.Single(email.Recipients));
        Assert.Equal(JobStatus.Pending, job.Status);
        Assert.Equal(0, job.Attempts);
        job.MarkAsProcessing(TimeSpan.FromMinutes(5));
        await db.SaveChangesAsync(ct);
        await handler.HandleAsync(job, ct);
        Assert.Equal(["one@example.invalid", "three@example.invalid"], email.Recipients);
        var slots = await db.MailDispatchReceipts.AsNoTracking().ToListAsync(ct);
        Assert.Equal(3, slots.Count);
        Assert.Single(slots, slot => slot.State == DispatchState.Retired);
    }

    private sealed class Approvers : IIdentityUserDirectory
    {
        public required IReadOnlyList<IdentityUser> Current { get; set; }

        public Task<IReadOnlyList<IdentityUser>> GetUsersWithPermissionAsync(
            string permission, CancellationToken cancellationToken = default)
        {
            Assert.Equal(Permissions.RefTests.Approve, permission);
            return Task.FromResult(Current);
        }
    }

    [Fact]
    public async Task FailedSendToOneApproverStillAttemptsEveryoneAndLeavesJobPendingForRetry()
    {
        var cancellationToken = TestContext.Current.CancellationToken;
        using var auth0Provider = Auth0ManagementTestServices.CreateProvider();
        using var database = SqliteTestDatabase.Create();
        await using var context = database.CreateContext();
        var attempt = await SeedPendingAsync(context);
        var emailService = new RecordingEmailService(
            new EmailException("direct-target-exact@example.org") { ConfirmedRejection = true },
            failFor: "direct-target-exact@example.org");
        var handler = new ApprovalNotificationEmailJobHandler(
            auth0Provider.GetRequiredService<IAuth0ManagementService>(),
            emailService,
            new EmailConfiguration { BaseUrl = "https://ref-test.example" },
            context,
            new RefTestExpirationConfiguration(),
            NullLogger<ApprovalNotificationEmailJobHandler>.Instance,
            FeatureCreationTests.Access(), FeatureDeliveryTests.Receipts(database));
        var payload = new ApprovalNotificationEmailPayload(
            "Test Creator",
            "creator@example.org",
            "Season",
            [new ApprovalNotificationRefTestItem(
                attempt.Id,
                "Ref",
                "Test",
                "participant@example.org",
                ScheduledAt: null)]);
        var job = Job.Create(JobType.ApprovalNotificationEmail, JsonSerializer.Serialize(payload));
        job.MarkAsProcessing(TimeSpan.FromMinutes(5));
        context.Jobs.Add(job);
        await context.SaveChangesAsync(cancellationToken);

        var services = new ServiceCollection();
        services.AddKeyedSingleton<IJobHandler>(JobType.ApprovalNotificationEmail, handler);
        using var serviceProvider = services.BuildServiceProvider();
        await BackgroundJobService.ProcessJobAsync(
            job,
            serviceProvider,
            new EfJobQueueStore(context, NullLogger<EfJobQueueStore>.Instance),
            NullLogger.Instance,
            maxAttempts: 3,
            cancellationToken);

        await using var verificationContext = database.CreateContext();
        var retriedJob = await verificationContext.Jobs.FindAsync([job.Id], cancellationToken);

        Assert.NotNull(retriedJob);
        Assert.Equal(JobStatus.Pending, retriedJob.Status);
        Assert.Equal(1, retriedJob.Attempts);
        Assert.Null(retriedJob.LockedUntil);
        Assert.Equal(
            ExpectedApproverEmails.OrderBy(email => email, StringComparer.Ordinal),
            emailService.Recipients.OrderBy(email => email, StringComparer.Ordinal));
    }

    private static async Task<RefTest> SeedPendingAsync(RefTestManagementContext context)
    {
        var title = RefTestTitle.Create("Season");
        var attempt = RefTest.Create(title.Id, "Current", "Participant", "current@example.org",
            1, 30, ["q"], false, false, requiresApproval: true, creatorEmail: "creator@example.org",
            now: new DateTime(2026, 10, 24, 12, 0, 0, DateTimeKind.Utc));
        context.AddRange(title, attempt);
        await context.SaveChangesAsync(TestContext.Current.CancellationToken);
        return attempt;
    }

    private static readonly string[] ExpectedApproverEmails =
    [
        "direct-target-exact@example.org",
        "direct-target-superadmin@example.org",
        "direct-target-wildcard@example.org",
        "role-target-exact@example.org",
        "role-target-superadmin@example.org",
        "role-target-wildcard@example.org",
    ];

    internal sealed class RecordingEmailService(Exception? failure = null, string? failFor = null) : IEmailService
    {
        public List<string> Recipients { get; } = [];
        public string? CallerOrigin { get; private set; }
        public List<(string FullName, string Email, RefTestWindow Window)> Rows { get; private set; } = [];
        public string? RejectionReason { get; private set; }
        public Func<CancellationToken, Task>? BeforeNotification { get; init; }
        public Func<CancellationToken, Task>? AfterNotification { get; init; }

        public async Task<bool> SendApprovalNotificationAsync(
            string approverName,
            string approverEmail,
            string creatorName,
            string? titleValue,
            List<(string FullName, string Email, RefTestWindow Window)> refTestItems,
            string baseUrl,
            Func<CancellationToken, Task<bool>> finalDeliverabilityCheck,
            CancellationToken cancellationToken)
        {
            if (BeforeNotification is not null)
                await BeforeNotification(cancellationToken);
            if (!await finalDeliverabilityCheck(cancellationToken))
                return false;
            CallerOrigin = baseUrl;
            Recipients.Add(approverEmail);
            Rows = refTestItems;
            if (failure is not null && (failFor is null || failFor == approverEmail))
                throw failure;
            if (AfterNotification is not null)
                await AfterNotification(cancellationToken);
            return true;
        }

        public Task<bool> SendRefTestInvitationAsync(
            Guid refTestId,
            string name,
            string email,
            string token,
            int numberOfQuestions,
            int maxTimeInMinutes,
            RefTestWindow window,
            Func<CancellationToken, Task<bool>> finalDeliverabilityCheck,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> SendRefTestResultsAsync(
            Guid refTestId,
            string name,
            string email,
            int questionScore,
            int answerScore,
            int totalQuestions,
            int answerTotal,
            double percentage,
            List<string> selectedAnswerIds,
            List<string> wrongQuestionIds,
            List<string> wrongAnswerIds,
            List<Question> questionsWithCorrectAnswers,
            bool scheduleEmail,
            CancellationToken cancellationToken,
            ScoringOutcome outcome,
            ScoringPolicy? policy,
            Func<CancellationToken, Task<bool>> finalDeliverabilityCheck) => throw new NotSupportedException();

        public Task<bool> SendReportEmailAsync(
            string recipientEmail,
            byte[]? excelReport,
            byte[]? pdfReport,
            DateTimeOffset reportDate,
            int refTestCount,
            CancellationToken cancellationToken,
            Func<CancellationToken, Task<bool>>? finalDeliverabilityCheck = null) => throw new NotSupportedException();

        public async Task<bool> SendApprovalDecisionAsync(
            string creatorName,
            string creatorEmail,
            string approverName,
            bool isApproved,
            string? rejectionReason,
            string? titleValue,
            List<(string FullName, string Email, RefTestWindow Window)> refTestItems,
            Func<CancellationToken, Task<bool>> finalDeliverabilityCheck,
            CancellationToken cancellationToken)
        {
            if (!await finalDeliverabilityCheck(cancellationToken))
                return false;
            Recipients.Add(creatorEmail);
            Rows = refTestItems;
            RejectionReason = rejectionReason;
            return true;
        }

        public Task<bool> SendPersonalDataExportVerificationAsync(
            string recipientEmail,
            string challengeKey,
            DateTime expiresAt,
            Func<CancellationToken, Task<bool>> finalDeliverabilityCheck,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> SendPrivacyWithdrawalVerificationAsync(
            string recipientEmail,
            string challengeKey,
            DateTime expiresAt,
            Func<CancellationToken, Task<bool>> finalDeliverabilityCheck,
            CancellationToken cancellationToken) => throw new NotSupportedException();

        public Task<bool> SendPersonalDataExportAsync(
            string recipientEmail,
            IReadOnlyList<EmailAttachment> attachments,
            Func<CancellationToken, Task<bool>> finalDeliverabilityCheck,
            CancellationToken cancellationToken) => throw new NotSupportedException();
    }
}
