using System.Reflection;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class InvitationEmailJobHandlerTests
{
    private static readonly DateTime Dispatch = new(2031, 1, 1, 9, 0, 0, DateTimeKind.Utc);
    private static readonly RefTestSchedule Schedule = new(InvitationMode.Scheduled, Dispatch,
        Dispatch.AddDays(10), Dispatch.AddDays(17), "Europe/Brussels");

    private sealed class Clock(DateTime now) : TimeProvider
    {
        public DateTime Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Fact]
    public async Task EarlyClaimDefersAndThenSendsOnceAtDispatchWithTheFullWindow()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var protection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        var clock = new Clock(Dispatch.AddSeconds(-1));
        var (attempt, job) = await CreateInvitationJobAsync(db, protection, ct, Schedule, InvitationIntent.Automatic);
        var mail = CreateEmailService(true);
        var spy = (EmailServiceProxy)(object)mail;
        var handler = new InvitationEmailJobHandler(mail, db, CreateSubscriptionService(), protection,
            NullLogger<InvitationEmailJobHandler>.Instance, timeProvider: clock,
            features: FeatureCreationTests.Access(), receipts: FeatureDeliveryTests.Receipts(database, clock));

        await handler.HandleAsync(job, ct);
        Assert.Equal(0, spy.Preparations);
        Assert.Equal(JobStatus.Pending, job.Status);
        Assert.Equal(Dispatch, job.ExecuteAfter);
        Assert.Null(job.LockedUntil);
        Assert.Equal(0, job.Attempts);
        await db.SaveChangesAsync(ct);
        clock.Now = Dispatch;
        var queue = new EfJobQueueStore(db, NullLogger<EfJobQueueStore>.Instance, clock);
        var claimed = await queue.ClaimJobAsync(job.Id, 3, TimeSpan.FromMinutes(1), ct);
        Assert.NotNull(claimed);
        await handler.HandleAsync(claimed, ct);
        await handler.HandleAsync(claimed, ct);

        Assert.Equal(1, spy.Submissions);
        Assert.Equal(new RefTestWindow(Schedule.OpensAtUtc, Schedule.StartBeforeUtc, Schedule.TimeZoneId), spy.Window);
        Assert.Equal(Dispatch, attempt.InvitationSentAt);
        Assert.Null(attempt.ProtectedInvitationToken);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SettingsLossOrDispatchPauseBeforeHandoffKeepsTheOriginalInvitationDue(bool outage)
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var clock = new Clock(Dispatch);
        var protection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        var (attempt, job) = await CreateInvitationJobAsync(db, protection, ct, Schedule, InvitationIntent.Automatic);
        var due = job.ExecuteAfter;
        var mail = CreateEmailService(true);
        var spy = (EmailServiceProxy)(object)mail;
        var settings = new DispatchSettings();
        spy.BeforeCheck = () =>
        {
            settings.Outage = outage;
            settings.Enabled = false;
            return Task.CompletedTask;
        };
        var handler = new InvitationEmailJobHandler(mail, db, CreateSubscriptionService(), protection,
            NullLogger<InvitationEmailJobHandler>.Instance, timeProvider: clock,
            features: FeatureCreationTests.Access(settings), receipts: FeatureDeliveryTests.Receipts(database, clock));

        await handler.HandleAsync(job, ct);
        Assert.Equal(0, spy.Submissions);
        Assert.Equal(JobDisposition.Held, job.Disposition);
        Assert.Equal(0, job.Attempts);
        Assert.Equal(due, job.ExecuteAfter);
        Assert.False(await db.MailDispatchReceipts.AnyAsync(ct));
        Assert.Null(attempt.InvitationSentAt);

        settings.Outage = false;
        settings.Enabled = true;
        clock.Now = Schedule.StartBeforeUtc;
        job.MarkAsProcessing(TimeSpan.FromMinutes(2), clock.Now);
        await db.SaveChangesAsync(ct);
        await handler.HandleAsync(job, ct);
        Assert.Equal(JobDisposition.Obsolete, job.Disposition);
        Assert.Equal(1, spy.Preparations);
        Assert.Equal(0, spy.Submissions);
    }

    private sealed class DispatchSettings : ISettingsStore
    {
        public bool Enabled { get; set; } = true;
        public bool Outage { get; set; }

        public Task<SettingsSnapshot> ReadAsync(CancellationToken ct)
        {
            if (Outage) throw new InvalidOperationException();
            return FeatureCreationTests.Reader(SettingsBaseline.Default.Values with
            {
                Features = FeatureSelection.Defaults.With(SettingId.FeatureDispatchInvitations, Enabled)
            }).ReadAsync(ct);
        }

        public Task<SettingsSnapshot> CommitAsync(long revision, IReadOnlyList<SettingsChange> edits, CancellationToken ct) =>
            throw new NotSupportedException();
    }

    [Theory]
    [InlineData("withdraw")]
    [InlineData("cancel")]
    [InlineData("reschedule")]
    [InlineData("rotate")]
    [InlineData("expired")]
    [InlineData("deadline")]
    [InlineData("address")]
    [InlineData("name")]
    public async Task RechecksTheClaimAndCurrentAttemptAfterRendering(string change)
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var protection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        var clock = new Clock(Dispatch);
        var (_, job) = await CreateInvitationJobAsync(db, protection, ct, Schedule, InvitationIntent.Automatic);
        var mail = CreateEmailService(true);
        var spy = (EmailServiceProxy)(object)mail;
        spy.BeforeCheck = async () =>
        {
            await using var other = database.CreateContext();
            var current = await other.RefTests.SingleAsync(ct);
            switch (change)
            {
                case "withdraw": current.Anonymize(clock.Now); break;
                case "cancel": (await other.Jobs.SingleAsync(ct)).Cancel("cancelled", clock.Now); break;
                case "reschedule":
                    current.ReplaceSchedule(new RefTestSchedule(InvitationMode.AtOpening,
                        Schedule.OpensAtUtc, Schedule.OpensAtUtc, Schedule.StartBeforeUtc, "UTC"));
                    break;
                case "rotate": current.RegenerateToken(); break;
                case "expired": current.Expire(clock.Now); break;
                case "deadline": clock.Now = Schedule.StartBeforeUtc; break;
                case "address": current.UpdateBasicDetails(current.FirstName, current.LastName, "updated@example.invalid"); break;
                case "name": current.UpdateBasicDetails("Test", "Updated", current.Email); break;
            }
            await other.SaveChangesAsync(ct);
        };
        var handler = new InvitationEmailJobHandler(mail, db, CreateSubscriptionService(), protection,
            NullLogger<InvitationEmailJobHandler>.Instance, timeProvider: clock,
            features: FeatureCreationTests.Access(), receipts: FeatureDeliveryTests.Receipts(database, clock));

        await handler.HandleAsync(job, ct);

        Assert.Equal(1, spy.Preparations);
        Assert.Equal(0, spy.Submissions);
        Assert.Null((await db.RefTests.AsNoTracking().SingleAsync(ct)).InvitationSentAt);
        if (change == "address")
        {
            Assert.Equal(JobDisposition.Obsolete, job.Disposition);
            Assert.False(await db.MailDispatchReceipts.AnyAsync(ct));
        }
        if (change == "name")
        {
            Assert.Equal(JobStatus.Pending, job.Status);
            Assert.Equal(0, job.Attempts);
            job.MarkAsProcessing(TimeSpan.FromMinutes(2), clock.Now);
            await db.SaveChangesAsync(ct);
            spy.BeforeCheck = null;
            await handler.HandleAsync(job, ct);
            Assert.Equal(2, spy.Preparations);
            Assert.Equal(1, spy.Submissions);
            Assert.Equal("Test Updated", spy.Name);
            Assert.Equal("ada@example.org", spy.Recipient);
        }
    }

    [Theory]
    [InlineData(InvitationIntent.Automatic, false)]
    [InlineData(InvitationIntent.Manual, true)]
    public async Task OnlyAnExplicitRequestCanSendWhenAutomaticMailIsOff(InvitationIntent intent, bool sent)
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var protection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        var disabled = new RefTestSchedule(InvitationMode.Disabled, null, Schedule.OpensAtUtc,
            Schedule.StartBeforeUtc, "UTC");
        var (attempt, job) = await CreateInvitationJobAsync(db, protection, ct, disabled, intent);
        var mail = CreateEmailService(true);
        var handler = new InvitationEmailJobHandler(mail, db, CreateSubscriptionService(), protection,
            NullLogger<InvitationEmailJobHandler>.Instance, timeProvider: new Clock(Dispatch),
            features: FeatureCreationTests.Access(), receipts: FeatureDeliveryTests.Receipts(database, new Clock(Dispatch)));

        await handler.HandleAsync(job, ct);

        Assert.Equal(sent ? 1 : 0, ((EmailServiceProxy)(object)mail).Submissions);
        Assert.Equal(sent, attempt.InvitationSentAt.HasValue);
    }

    [Theory]
    [InlineData("name", true)]
    [InlineData("address", false)]
    [InlineData("schedule", false)]
    public async Task OldPayloadUsesTheCurrentNameOnlyForTheOriginalBindingAndSchedule(string change, bool sent)
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var protection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        var (attempt, job) = await CreateInvitationJobAsync(db, protection, ct);
        await using (var other = database.CreateContext())
        {
            var current = await other.RefTests.SingleAsync(ct);
            current.UpdateBasicDetails("Test", "Changed", change == "address" ? "current@example.invalid" : current.Email);
            if (change == "schedule")
                current.ReplaceSchedule(Schedule);
            await other.SaveChangesAsync(ct);
        }
        var mail = CreateEmailService(true);
        var handler = new InvitationEmailJobHandler(mail, db, CreateSubscriptionService(), protection,
            NullLogger<InvitationEmailJobHandler>.Instance, features: FeatureCreationTests.Access(),
            receipts: FeatureDeliveryTests.Receipts(database));
        await handler.HandleAsync(job, ct);

        var spy = (EmailServiceProxy)(object)mail;
        Assert.Equal(sent ? 1 : 0, spy.Preparations);
        Assert.Equal(sent ? 1 : 0, spy.Submissions);
        Assert.Equal(sent ? "Test Changed" : null, spy.Name);
        Assert.Equal(sent ? attempt.Email : null, spy.Recipient);
        Assert.Equal(sent, (await db.RefTests.AsNoTracking().SingleAsync(ct)).InvitationSentAt.HasValue);
        if (!sent)
            Assert.Equal(JobDisposition.Obsolete, job.Disposition);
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
            NullLogger<InvitationEmailJobHandler>.Instance, features: FeatureCreationTests.Access(),
            receipts: FeatureDeliveryTests.Receipts(database));

        await handler.HandleAsync(job, ct);

        Assert.NotNull(refTest.InvitationSentAt);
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
            NullLogger<InvitationEmailJobHandler>.Instance, features: FeatureCreationTests.Access(),
            receipts: FeatureDeliveryTests.Receipts(database));

        await Assert.ThrowsAsync<EmailException>(() => handler.HandleAsync(job, ct));

        Assert.Null(refTest.InvitationSentAt);
        Assert.Equal(JobStatus.Processing, job.Status);
        Assert.Equal(DispatchState.Ready, (await context.MailDispatchReceipts.SingleAsync(ct)).State);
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
            NullLogger<InvitationEmailJobHandler>.Instance, features: FeatureCreationTests.Access(),
            receipts: FeatureDeliveryTests.Receipts(database));

        await handler.HandleAsync(job, ct);

        Assert.Null(refTest.InvitationSentAt);
        Assert.Equal(JobDisposition.ReconciliationRequired, job.Disposition);
        Assert.Equal(DispatchState.Uncertain, (await context.MailDispatchReceipts.SingleAsync(ct)).State);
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
            numberOfQuestions: 10,
            maxTimeInMinutes: 30,
            questionIds: ["q1"],
            sendInvitationAutomatically: true,
            sendResultsAutomatically: true);
        var staleToken = refTest.GetIssuedToken();
        refTest.RegenerateToken();
        var tokenProtection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        refTest.StoreProtectedInvitationToken(tokenProtection.Protect(refTest.GetIssuedToken()));

        var payload = new InvitationEmailPayload(refTest.Id, RefTest.HashToken(staleToken));
        var job = Job.Create(JobType.InvitationEmail, JsonSerializer.Serialize(payload));
        context.RefTests.Add(refTest);
        context.Jobs.Add(job);
        await context.SaveChangesAsync(ct);

        var handler = new InvitationEmailJobHandler(
            null!,
            context,
            null!,
            tokenProtection,
            NullLogger<InvitationEmailJobHandler>.Instance, features: FeatureCreationTests.Access(),
            receipts: FeatureDeliveryTests.Receipts(database));

        await handler.HandleAsync(job, ct);

        Assert.Null(refTest.InvitationSentAt);
        Assert.NotNull(refTest.ProtectedInvitationToken);
    }

    [Fact]
    public async Task MissingLegacyQueueDelayCannotSendBeforeThePlannedOpening()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var protection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        var (attempt, job) = await CreateInvitationJobAsync(db, protection, ct, legacyOpening: Dispatch);
        var mail = CreateEmailService(true);
        var handler = new InvitationEmailJobHandler(mail, db, CreateSubscriptionService(), protection,
            NullLogger<InvitationEmailJobHandler>.Instance, timeProvider: new Clock(Dispatch.AddSeconds(-1)),
            features: FeatureCreationTests.Access(), receipts: FeatureDeliveryTests.Receipts(database, new Clock(Dispatch)));

        await handler.HandleAsync(job, ct);

        Assert.Equal(0, ((EmailServiceProxy)(object)mail).Preparations);
        Assert.Null(attempt.InvitationSentAt);
        Assert.Equal(Dispatch, job.ExecuteAfter);
    }

    [Fact]
    public async Task LegacyJobCannotOverrideDisablingAutomaticMail()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var protection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        var (attempt, job) = await CreateInvitationJobAsync(db, protection, ct);
        attempt.UpdateNotificationSettings(sendInvitationsAutomatically: false);
        await db.SaveChangesAsync(ct);
        var mail = CreateEmailService(true);
        var handler = new InvitationEmailJobHandler(mail, db, CreateSubscriptionService(), protection,
            NullLogger<InvitationEmailJobHandler>.Instance, features: FeatureCreationTests.Access(),
            receipts: FeatureDeliveryTests.Receipts(database));

        await handler.HandleAsync(job, ct);

        Assert.Equal(0, ((EmailServiceProxy)(object)mail).Preparations);
        Assert.Null(attempt.InvitationSentAt);
    }

    private static async Task<(RefTest RefTest, Job Job)> CreateInvitationJobAsync(
        RefTestManagementContext context,
        RefTestInvitationTokenProtection tokenProtection,
        CancellationToken cancellationToken,
        RefTestSchedule? schedule = null,
        InvitationIntent? intent = null,
        DateTime? legacyOpening = null)
    {
        var title = RefTestTitle.Create("Season opener");
        context.RefTestTitles.Add(title);
        await context.SaveChangesAsync(cancellationToken);

        var refTest = RefTest.Create(
            title.Id,
            "Ada",
            "Lovelace",
            "ada@example.org",
            numberOfQuestions: 10,
            maxTimeInMinutes: 30,
            questionIds: ["q1"],
            sendInvitationAutomatically: schedule?.Mode != InvitationMode.Disabled,
            sendResultsAutomatically: true,
            scheduledAt: legacyOpening,
            now: schedule is null && legacyOpening is null ? null : Dispatch.AddDays(-1),
            schedule: schedule);
        var token = refTest.GetIssuedToken();
        refTest.StoreProtectedInvitationToken(tokenProtection.Protect(token));
        var json = schedule is null
            ? JsonSerializer.Serialize(new
            {
                refTestId = refTest.Id, name = "Old", email = "old@example.invalid", tokenHash = refTest.Token,
                numberOfQuestions = 1, maxTimeInMinutes = 1
            })
            : JsonSerializer.Serialize(new InvitationEmailPayload(refTest.Id, refTest.Token, refTest.ScheduleRevision, intent));
        var job = Job.Create(JobType.InvitationEmail, json, now: refTest.CreatedAt,
            refTestId: schedule is null ? null : refTest.Id);
        job.MarkAsProcessing(TimeSpan.FromMinutes(2), schedule is null && legacyOpening is null ? null : Dispatch);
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
        public bool WasAccepted { get; set; }
        public Exception? Failure { get; set; }
        public int Preparations { get; private set; }
        public int Submissions { get; private set; }
        public string? Name { get; private set; }
        public string? Recipient { get; private set; }
        public RefTestWindow? Window { get; private set; }
        public Func<Task>? BeforeCheck { get; set; }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name != nameof(IEmailService.SendRefTestInvitationAsync))
                throw new NotSupportedException();

            return SubmitAsync(args!);
        }

        private async Task<bool> SubmitAsync(object?[] args)
        {
            Preparations++;
            if (BeforeCheck is not null)
                await BeforeCheck();
            var check = (Func<CancellationToken, Task<bool>>)args[7]!;
            if (!await check((CancellationToken)args[8]!))
                return false;
            Submissions++;
            Name = (string)args[1]!;
            Recipient = (string)args[2]!;
            Window = (RefTestWindow)args[6]!;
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
