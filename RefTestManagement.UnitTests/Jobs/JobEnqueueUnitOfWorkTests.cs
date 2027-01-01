using System.Data;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>
/// The Jobs table is an outbox. A job row is the durable promise that a side effect still owes to
/// happen, so an entity whose existence implies that side effect must be committed in the same
/// transaction as its job — otherwise a crash between the two writes leaves, for example, a
/// RefTest whose invitation is never sent.
/// </summary>
/// <remarks>
/// These tests work at the <see cref="JobEnqueueService"/> boundary rather than through the
/// GraphQL mutations, because that is where the unit-of-work decision actually lives. The
/// mutations only choose which mode to ask for.
/// </remarks>
public sealed class JobEnqueueUnitOfWorkTests
{
    private sealed class FailingSettings : Handball.Belgium.RefTestManagement.Application.Abstractions.ISettingsReader
    {
        public Task<SettingsSnapshot> ReadAsync(CancellationToken ct) =>
            throw new InvalidOperationException("synthetic-provider-canary");
    }

    [Fact]
    public async Task ReenablingAutomationDoesNotRevealTheSettingsProviderFailure()
    {
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var queue = new JobEnqueueService(db, TokenProtection(), NullLogger<JobEnqueueService>.Instance,
            settingsReader: new FailingSettings());
        var error = await Assert.ThrowsAsync<SettingsValidationException>(() =>
            queue.GetResultDelayMinutesAsync(TestContext.Current.CancellationToken));
        Assert.Equal("SETTINGS_UNAVAILABLE", error.Code);
        Assert.DoesNotContain("synthetic-provider-canary", error.ToString());
    }

    private static readonly DateTime CorrectionTime = new(2035, 3, 10, 12, 0, 0, DateTimeKind.Utc);

    private static RefTest SeedRecipient(RefTestManagementContext db, RefTestInvitationTokenProtection protection,
        bool scheduled = false, bool automatic = true)
    {
        var title = RefTestTitle.Create("Test");
        var now = CorrectionTime;
        var schedule = scheduled ? new RefTestSchedule(InvitationMode.Scheduled, now.AddDays(1),
            now.AddDays(2), now.AddDays(7), "UTC") : null;
        var attempt = RefTest.Create(title.Id, "Test", "Fixture", "first@example.invalid", 1, 30, ["q"],
            automatic, false, now: now.AddHours(-1), schedule: schedule);
        attempt.StoreProtectedInvitationToken(protection.Protect(attempt.GetIssuedToken()));
        db.AddRange(title, attempt);
        return attempt;
    }

    private static Job Invitation(RefTest attempt, InvitationIntent? intent = InvitationIntent.Automatic,
        bool indexed = true) =>
        Job.Create(JobType.InvitationEmail, JsonSerializer.Serialize(
                new InvitationEmailPayload(attempt.Id, attempt.Token, attempt.ScheduleRevision, intent),
                JsonSerializerOptions.Web),
            now: CorrectionTime.AddMinutes(-10), refTestId: indexed ? attempt.Id : null);

    private static MailDispatchReceipt ReserveSlot(Job job)
    {
        job.MarkAsProcessing(TimeSpan.FromMinutes(1), CorrectionTime.AddMinutes(-5));
        // These terminal or in-flight slots are never eligible for a new handoff.
        job.ProtectRecipientKey(Guid.NewGuid().ToString("N"));
        var receipt = MailDispatchReceipt.Create(job.Id, new string('A', 64), CorrectionTime.AddMinutes(-5));
        receipt.Transition(DispatchState.Reserved, CorrectionTime.AddMinutes(-5));
        return receipt;
    }

    private static async Task<RecipientInvitationOutcome> CorrectAsync(SqliteTestDatabase database,
        RefTestInvitationTokenProtection protection, CancellationToken ct, DateTime? at = null)
    {
        var now = at ?? CorrectionTime;
        await using var db = database.CreateContext();
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var attempt = await db.RefTests.SingleAsync(ct);
        var work = await RecipientInvitationWork.RetireAsync(db, attempt, now, ct);
        attempt.UpdateBasicDetails(attempt.FirstName, attempt.LastName, "corrected@example.invalid");
        var result = work.Stage(db, attempt, protection, now, TimeSpan.FromDays(7), 3, request: false);
        await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return result;
    }

    [Theory]
    [InlineData(InvitationIntent.Automatic, 0, 1)]
    [InlineData(InvitationIntent.Manual, 2, 2)]
    [InlineData(null, 0, 0)]
    public async Task CorrectionCarriesOnePromiseWithItsIntentHoldAndRemainingBudget(
        InvitationIntent? intent, int retryDay, int expectedDay)
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var seed = database.CreateContext();
        var protection = TokenProtection();
        var attempt = SeedRecipient(seed, protection, scheduled: intent == InvitationIntent.Automatic,
            automatic: intent != InvitationIntent.Manual);
        var job = Invitation(attempt, intent, indexed: false);
        // A retry can also be held before the first provider reservation.
        job.MarkAsProcessing(TimeSpan.FromMinutes(1), CorrectionTime.AddMinutes(-5));
        job.MarkAsFailed("Retry", 3, CorrectionTime.AddMinutes(-4));
        job.DeferUntil(CorrectionTime.AddDays(retryDay));
        job.Hold(CorrectionTime.AddDays(3));
        seed.Add(job);
        if (intent.HasValue)
            seed.Add(Invitation(attempt, intent));
        await seed.SaveChangesAsync(ct);

        Assert.Equal(RecipientInvitationOutcome.Carried, await CorrectAsync(database, protection, ct));

        await using var observer = database.CreateContext();
        var saved = await observer.RefTests.SingleAsync(ct);
        var successor = await observer.Jobs.SingleAsync(j => j.Status == JobStatus.Pending, ct);
        Assert.Equal(intent.HasValue ? 2 : 1, await observer.Jobs.CountAsync(j => j.Status == JobStatus.Cancelled, ct));
        Assert.NotEqual(job.Id, successor.Id);
        Assert.Equal(attempt.Id, successor.RefTestId);
        Assert.Equal(CorrectionTime.AddDays(expectedDay), successor.ExecuteAfter);
        Assert.Equal(job.HeldUntil, successor.HeldUntil);
        Assert.Equal(JobDisposition.Held, successor.Disposition);
        Assert.Equal(1, successor.Attempts);
        Assert.Null(successor.ProtectedRecipientKey);
        Assert.False(await observer.MailDispatchReceipts.AnyAsync(ct));
        var payload = JsonSerializer.Deserialize<InvitationEmailPayload>(successor.Payload, JsonSerializerOptions.Web)!;
        Assert.Equal(attempt.Id, payload.RefTestId);
        Assert.Equal(intent ?? InvitationIntent.Automatic, payload.Intent);
        Assert.Equal(attempt.ScheduleRevision, payload.ScheduleRevision);
        Assert.True(saved.Token != attempt.Token && saved.Token == payload.TokenHash);
        Assert.True(saved.Token == RefTest.HashToken(protection.Unprotect(saved.ProtectedInvitationToken!)));
    }

    [Theory]
    [InlineData("deadline")]
    [InlineData("late-retry")]
    [InlineData("exhausted")]
    [InlineData("expired-lease")]
    [InlineData("retimed")]
    [InlineData("missing-intent")]
    public async Task CorrectionRetiresIneligibleWorkWithoutStartingANewPromise(string reason)
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var seed = database.CreateContext();
        var protection = TokenProtection();
        var attempt = SeedRecipient(seed, protection, scheduled: true);
        var job = Invitation(attempt, reason == "missing-intent" ? null : InvitationIntent.Automatic);
        if (reason == "late-retry")
            job.DeferUntil(attempt.StartBeforeUtc!.Value);
        if (reason == "retimed")
            attempt.ReplaceSchedule(new RefTestSchedule(InvitationMode.AtOpening, attempt.ScheduledAt,
                attempt.ScheduledAt!.Value, attempt.StartBeforeUtc!.Value, "UTC"));
        if (reason == "exhausted")
        {
            for (var i = 0; i < 3; i++)
            {
                job.MarkAsProcessing(TimeSpan.FromMinutes(1), CorrectionTime);
                job.MarkAsFailed("Retry under a previously higher limit", 4, CorrectionTime);
            }
        }
        if (reason == "expired-lease")
        {
            for (var i = 0; i < 3; i++)
                job.MarkAsProcessing(TimeSpan.FromMinutes(1), CorrectionTime.AddMinutes(i - 3));
        }
        seed.Add(job);
        await seed.SaveChangesAsync(ct);

        var now = reason == "deadline" ? attempt.StartBeforeUtc!.Value : CorrectionTime;
        Assert.Equal(RecipientInvitationOutcome.Deferred, await CorrectAsync(database, protection, ct, now));
        await using var observer = database.CreateContext();
        Assert.Equal(JobStatus.Cancelled, (await observer.Jobs.SingleAsync(ct)).Status);
        Assert.Null((await observer.RefTests.SingleAsync(ct)).ProtectedInvitationToken);
    }

    [Theory]
    [InlineData("malformed")]
    [InlineData("quoted-revision")]
    [InlineData("legacy-retry")]
    [InlineData("legacy-completed")]
    public async Task CorrectionReconcilesUnverifiableWorkAndLeavesUnrelatedJobsAlone(string reason)
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var seed = database.CreateContext();
        var protection = TokenProtection();
        var attempt = SeedRecipient(seed, protection, scheduled: reason == "quoted-revision");
        var uncertain = reason switch
        {
            "malformed" => Job.Create(JobType.InvitationEmail, "{", refTestId: attempt.Id),
            // JsonSerializerOptions.Web accepts quoted numbers that the job worker rejects.
            "quoted-revision" => Job.Create(JobType.InvitationEmail, JsonSerializer.Serialize(new
            {
                refTestId = attempt.Id, tokenHash = attempt.Token, scheduleRevision = attempt.ScheduleRevision.ToString(),
                intent = InvitationIntent.Automatic
            }), refTestId: attempt.Id),
            _ => Invitation(attempt, indexed: false)
        };
        if (reason == "legacy-retry")
            uncertain.MarkAsFailed("Prior dispatcher without receipt support", 3, CorrectionTime);
        if (reason == "legacy-completed")
            uncertain.MarkAsCompleted(CorrectionTime);
        var unaffected = new[]
        {
            Job.Create(JobType.InvitationEmail, "{"),
            Job.Create(JobType.InvitationEmail, "{}", refTestId: Guid.NewGuid()),
            Job.Create(JobType.ResultEmail, "{}", refTestId: attempt.Id),
            Job.Create(JobType.RefTestExpiration, "{}", refTestId: attempt.Id)
        };
        seed.AddRange(uncertain, Invitation(attempt));
        seed.Jobs.AddRange(unaffected);
        await seed.SaveChangesAsync(ct);

        Assert.Equal(RecipientInvitationOutcome.Reconciliation, await CorrectAsync(database, protection, ct));
        await using var observer = database.CreateContext();
        var jobs = await observer.Jobs.ToListAsync(ct);
        var prior = jobs.Single(j => j.Id == uncertain.Id);
        if (reason == "legacy-completed")
            Assert.Equal(JobStatus.Completed, prior.Status);
        else
            Assert.Equal(JobDisposition.ReconciliationRequired, prior.Disposition);
        Assert.Equal(unaffected.Select(j => j.Id).Order(), jobs.Where(j => j.Status == JobStatus.Pending)
            .Select(j => j.Id).Order());
    }

    [Theory]
    [InlineData(DispatchState.Uncertain, false, false)]
    [InlineData(DispatchState.Reserved, true, false)]
    [InlineData(DispatchState.Accepted, true, false)]
    [InlineData(DispatchState.Uncertain, true, true)]
    [InlineData(DispatchState.Uncertain, true, false, true)]
    public async Task TerminalDeliveryEvidenceOverridesDuplicatesOnlyForItsOwnCredential(
        DispatchState state, bool duplicate, bool olderGeneration, bool unreadable = false)
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var seed = database.CreateContext();
        var protection = TokenProtection();
        var attempt = SeedRecipient(seed, protection);
        var job = unreadable ? Job.Create(JobType.InvitationEmail, "{", refTestId: attempt.Id)
            : Invitation(attempt, indexed: false);
        var receipt = ReserveSlot(job);
        if (state != DispatchState.Reserved)
            receipt.Transition(state, CorrectionTime);
        if (state == DispatchState.Accepted)
            job.MarkAsCompleted(CorrectionTime);
        else
            job.RetireDelivery(JobDisposition.ReconciliationRequired, CorrectionTime);
        seed.AddRange(job, receipt);
        if (olderGeneration)
        {
            attempt.RegenerateToken();
            attempt.StoreProtectedInvitationToken(protection.Protect(attempt.GetIssuedToken()));
        }
        if (duplicate)
            seed.Add(Invitation(attempt));
        await seed.SaveChangesAsync(ct);

        var expected = olderGeneration ? RecipientInvitationOutcome.Carried : RecipientInvitationOutcome.Reconciliation;
        Assert.Equal(expected, await CorrectAsync(database, protection, ct));
        await using var observer = database.CreateContext();
        Assert.Equal(state, (await observer.MailDispatchReceipts.SingleAsync(ct)).State);
        Assert.Equal(olderGeneration ? 1 : 0, await observer.Jobs.CountAsync(j => j.Status == JobStatus.Pending, ct));
    }

    private static RefTestInvitationTokenProtection TokenProtection() =>
        new(new EphemeralDataProtectionProvider());

    private static JobEnqueueService Service(RefTestManagementContext context) =>
        Service(context, TokenProtection());

    private static JobEnqueueService Service(
        RefTestManagementContext context,
        RefTestInvitationTokenProtection tokenProtection) =>
        new(context, tokenProtection, NullLogger<JobEnqueueService>.Instance);

    /// <summary>
    /// Seeds the title a RefTest points at, then builds the RefTest. The foreign key is real in
    /// SQLite, so the title has to exist before the test row can be written.
    /// </summary>
    private static async Task<RefTest> NewRefTestAsync(SqliteTestDatabase db, CancellationToken ct)
    {
        var title = RefTestTitle.Create("Season opener");

        await using (var seeder = db.CreateContext())
        {
            seeder.RefTestTitles.Add(title);
            await seeder.SaveChangesAsync(ct);
        }

        return RefTest.Create(
            title.Id,
            "Ada",
            "Lovelace",
            "ada@example.org",
            numberOfQuestions: 10,
            maxTimeInMinutes: 30,
            questionIds: ["q1", "q2"],
            sendInvitationAutomatically: true,
            sendResultsAutomatically: true);
    }

    [Fact]
    public async Task PlanningOnlyJobIsStagedWithOnlyItsCompletionAndReleasedScope()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var mutation = database.CreateContext();
        await using var service = database.CreateContext();
        var attempt = await NewRefTestAsync(database, ct);
        mutation.RefTests.Add(attempt);
        var plan = ResultEmailPayload.Plan(attempt.Id, Guid.NewGuid(), PublicationContent.Score);
        await Service(service).EnqueueResultEmailAsync(plan, saveChanges: false,
            unitOfWorkContext: mutation, cancellationToken: ct);
        Assert.False(await service.Jobs.AnyAsync(ct));
        await mutation.SaveChangesAsync(ct);

        var job = await service.Jobs.SingleAsync(ct);
        Assert.Equal(attempt.Id, job.RefTestId);
        using var wire = System.Text.Json.JsonDocument.Parse(job.Payload);
        var root = wire.RootElement;
        Assert.Equal(["completionId", "content", "refTestId", "version"],
            root.EnumerateObject().Select(field => field.Name).Order(StringComparer.Ordinal));
        Assert.Equal(3, root.GetProperty("version").GetInt32());
        Assert.Equal(plan.CompletionId, root.GetProperty("completionId").GetGuid());
        Assert.Equal(plan.RefTestId, root.GetProperty("refTestId").GetGuid());
        Assert.Equal((int)PublicationContent.Score, root.GetProperty("content").GetInt32());
        Assert.False(await service.ResultDeliveryIntents.AnyAsync(ct));
    }

    [Fact]
    public async Task ResultTimingUsesTheCurrentScopedValueIncludingAnExplicitZero()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var db = database.CreateContext();
        var store = new EfSettingsStore(SettingsTestFactory.Audited(database), SettingsBaseline.Default);
        JobEnqueueService Open() => new(db, TokenProtection(), NullLogger<JobEnqueueService>.Instance,
            email: new() { ScheduledDelayMinutes = 13 }, settingsReader: new EffectiveSettingsReader(store));
        await store.CommitAsync(0, [new(SettingId.ScheduledDelayMinutes, new(Number: 19))], ct);
        var current = Open();
        Assert.Equal(19, await current.GetResultDelayMinutesAsync(ct));
        await store.CommitAsync(1, [new(SettingId.ScheduledDelayMinutes, new(Number: 0))], ct);
        Assert.Equal(19, await current.GetResultDelayMinutesAsync(ct));
        Assert.Equal(0, await Open().GetResultDelayMinutesAsync(ct));
    }

    [Fact]
    public async Task ManualInvitationHonorsTheLegacyOpeningOnlyWhenAutomaticMailIsEnabled()
    {
        var ct = TestContext.Current.CancellationToken;
        var opening = new DateTime(2035, 3, 10, 12, 0, 0, DateTimeKind.Utc);
        using var clock = new ExamSessionFixture { Now = opening.AddDays(-1) };
        await using var db = clock.CreateDbContext();
        var title = RefTestTitle.Create("Test");
        db.Add(title);
        var service = new JobEnqueueService(db, TokenProtection(), NullLogger<JobEnqueueService>.Instance, clock);
        foreach (var automatic in new[] { true, false })
        {
            var attempt = RefTest.Create(title.Id, "Test", "Fixture", "test@example.invalid", 1, 30, ["q"],
                automatic, false, scheduledAt: opening, now: clock.Now.UtcDateTime);
            db.Add(attempt);
            await service.EnqueueInvitationEmailAsync(attempt, intent: InvitationIntent.Manual, cancellationToken: ct);
            var job = await db.Jobs.AsNoTracking().SingleAsync(j => j.RefTestId == attempt.Id, ct);
            Assert.Equal(automatic ? opening : clock.Now.UtcDateTime, job.ExecuteAfter);
        }
    }

    [Fact]
    public async Task RescheduledUnsentInvitationReusesTheProtectedTokenAndBindsTheNewRevision()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var context = db.CreateContext();
        var attempt = await NewRefTestAsync(db, ct);
        context.RefTests.Add(attempt);
        var protection = TokenProtection();
        var service = Service(context, protection);
        await service.EnqueueInvitationEmailAsync(attempt, cancellationToken: ct);
        var credential = attempt.ProtectedInvitationToken;
        context.ChangeTracker.Clear();
        var reloaded = await context.RefTests.SingleAsync(ct);
        var opening = new DateTime(2040, 3, 10, 12, 0, 0, DateTimeKind.Utc);
        reloaded.ReplaceSchedule(new RefTestSchedule(InvitationMode.Scheduled, opening.AddDays(-3),
            opening, opening.AddDays(7), "UTC"));
        await service.EnqueueInvitationEmailAsync(reloaded, opening, intent: InvitationIntent.Manual, cancellationToken: ct);

        await using var observer = db.CreateContext();
        var saved = await observer.RefTests.SingleAsync(ct);
        Assert.Equal(credential, saved.ProtectedInvitationToken);
        var job = await observer.Jobs.SingleAsync(j => j.ExecuteAfter == opening.AddDays(-3), ct);
        using var payload = System.Text.Json.JsonDocument.Parse(job.Payload);
        Assert.Equal(saved.ScheduleRevision, payload.RootElement.GetProperty("scheduleRevision").GetInt64());
        Assert.Equal((int)InvitationIntent.Manual, payload.RootElement.GetProperty("intent").GetInt32());
        Assert.Equal(saved.Token, payload.RootElement.GetProperty("tokenHash").GetString());
        Assert.False(payload.RootElement.TryGetProperty("name", out _));
        Assert.False(payload.RootElement.TryGetProperty("email", out _));
        Assert.DoesNotContain(credential!, job.Payload, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(InvitationMode.Scheduled, -2, -1)]
    [InlineData(InvitationMode.Scheduled, 1, 1)]
    [InlineData(InvitationMode.AsSoonAsEligible, -2, -2)]
    [InlineData(InvitationMode.AtOpening, -2, 0)]
    public async Task ApprovalQueuesAtThePlannedInstantOrImmediatelyIfOverdue(
        InvitationMode mode, int approvalDay, int expectedDay)
    {
        var ct = TestContext.Current.CancellationToken;
        var opening = new DateTime(2035, 3, 10, 12, 0, 0, DateTimeKind.Utc);
        using var clock = new ExamSessionFixture { Now = opening.AddDays(approvalDay) };
        await using var db = clock.CreateDbContext();
        var title = RefTestTitle.Create("Test");
        DateTime? dispatch = mode switch
        {
            InvitationMode.Scheduled => opening.AddDays(-1),
            InvitationMode.AtOpening => opening,
            _ => null
        };
        var schedule = new RefTestSchedule(mode, dispatch, opening, opening.AddDays(7), "UTC");
        var attempt = RefTest.Create(title.Id, "Test", "Fixture", "test@example.invalid", 1, 30, ["q"],
            true, false, requiresApproval: true, now: opening.AddDays(-10), schedule: schedule);
        db.AddRange(title, attempt);
        attempt.Approve(clock.Now.UtcDateTime);
        var service = new JobEnqueueService(db, TokenProtection(), NullLogger<JobEnqueueService>.Instance, clock);
        await service.EnqueueInvitationEmailAsync(attempt, attempt.ScheduledAt, cancellationToken: ct);

        var job = await db.Jobs.AsNoTracking().SingleAsync(ct);
        Assert.Equal(clock.Now.UtcDateTime, job.CreatedAt);
        Assert.Equal(opening.AddDays(expectedDay), job.ExecuteAfter);
        Assert.Equal(schedule.StartBeforeUtc, (await db.RefTests.AsNoTracking().SingleAsync(ct)).StartBeforeUtc);
    }

    [Fact]
    public async Task StagedJobIsNotVisibleToOtherConnectionsUntilTheCallerSaves()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var context = db.CreateContext();
        var refTest = await NewRefTestAsync(db, ct);
        context.RefTests.Add(refTest);

        await Service(context).EnqueueInvitationEmailAsync(
            refTest, saveChanges: false, cancellationToken: ct);

        // A second context reads the database, not the first context's change tracker.
        await using (var observer = db.CreateContext())
        {
            Assert.Empty(await observer.Jobs.ToListAsync(ct));
            Assert.Empty(await observer.RefTests.ToListAsync(ct));
        }

        await context.SaveChangesAsync(ct);

        await using (var observer = db.CreateContext())
        {
            Assert.Single(await observer.Jobs.ToListAsync(ct));
            Assert.Single(await observer.RefTests.ToListAsync(ct));
        }
    }

    [Fact]
    public async Task EntityAndItsJobAreCommittedTogether()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var context = db.CreateContext();

        var refTest = await NewRefTestAsync(db, ct);
        context.RefTests.Add(refTest);
        var tokenProtection = TokenProtection();
        await Service(context, tokenProtection).EnqueueInvitationEmailAsync(
            refTest, saveChanges: false, cancellationToken: ct);

        await context.SaveChangesAsync(ct);

        await using var observer = db.CreateContext();
        Assert.Single(await observer.RefTests.ToListAsync(ct));
        var storedJob = await observer.Jobs.SingleAsync(ct);
        using var payload = System.Text.Json.JsonDocument.Parse(storedJob.Payload);
        Assert.Equal(refTest.Token, payload.RootElement.GetProperty("tokenHash").GetString());
        Assert.DoesNotContain(refTest.GetIssuedToken(), storedJob.Payload, StringComparison.Ordinal);
        var storedRefTest = await observer.RefTests.SingleAsync(ct);
        var protectedToken = Assert.IsType<string>(storedRefTest.ProtectedInvitationToken);
        Assert.NotEqual(refTest.GetIssuedToken(), protectedToken);
        Assert.Equal(refTest.GetIssuedToken(), tokenProtection.Unprotect(protectedToken));
    }

    [Fact]
    public async Task CallerCanStageAJobOnItsOwnUnitOfWorkContext()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var mutationContext = db.CreateContext();
        await using var serviceContext = db.CreateContext();
        var refTest = await NewRefTestAsync(db, ct);
        mutationContext.RefTests.Add(refTest);

        await Service(serviceContext).EnqueueInvitationEmailAsync(
            refTest,
            saveChanges: false,
            unitOfWorkContext: mutationContext,
            cancellationToken: ct);

        await mutationContext.SaveChangesAsync(ct);

        await using var observer = db.CreateContext();
        Assert.Single(await observer.Jobs.ToListAsync(ct));
    }

    [Fact]
    public async Task AFailedCommitLeavesNeitherTheEntityNorItsJob()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var context = db.CreateContext();

        var refTest = await NewRefTestAsync(db, ct);
        context.RefTests.Add(refTest);
        await Service(context).EnqueueInvitationEmailAsync(
            refTest, saveChanges: false, cancellationToken: ct);

        // Force the single SaveChanges to fail: a duplicate primary key is the cheapest way to
        // make the database reject the batch that carries both rows.
        await using (var seeder = db.CreateContext())
        {
            seeder.RefTests.Add(refTest);
            await seeder.SaveChangesAsync(ct);
        }

        await Assert.ThrowsAnyAsync<DbUpdateException>(() => context.SaveChangesAsync(ct));

        await using var observer = db.CreateContext();
        // Only the row the seeder wrote survives; crucially, no job was left behind.
        Assert.Empty(await observer.Jobs.ToListAsync(ct));
    }

    [Fact]
    public async Task ImmediateModeCommitsTheRefTestAndItsInvitationJobTogether()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        await using var context = db.CreateContext();
        var refTest = await NewRefTestAsync(db, ct);
        context.RefTests.Add(refTest);

        await Service(context).EnqueueInvitationEmailAsync(refTest, cancellationToken: ct);

        await using var observer = db.CreateContext();
        Assert.Single(await observer.Jobs.ToListAsync(ct));
        Assert.NotNull((await observer.RefTests.SingleAsync(ct)).ProtectedInvitationToken);
    }

    [Fact]
    public async Task StagedCancellationIsAlsoDeferred()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        var refTest = await NewRefTestAsync(db, ct);
        var refTestId = refTest.Id;

        await using (var seeder = db.CreateContext())
        {
            seeder.RefTests.Add(refTest);
            await Service(seeder).EnqueueInvitationEmailAsync(refTest, cancellationToken: ct);
        }

        await using var context = db.CreateContext();
        await Service(context).CancelPendingJobsForRefTestAsync(refTestId, saveChanges: false,
            cancellationToken: ct);

        await using (var observer = db.CreateContext())
            Assert.Equal(JobStatus.Pending, (await observer.Jobs.SingleAsync(ct)).Status);

        await context.SaveChangesAsync(ct);

        await using (var observer = db.CreateContext())
            Assert.Equal(JobStatus.Cancelled, (await observer.Jobs.SingleAsync(ct)).Status);
    }

    [Fact]
    public async Task CancellationFindsIndexedAndLegacyJobsForTheRefTestOnly()
    {
        var ct = TestContext.Current.CancellationToken;
        using var db = SqliteTestDatabase.Create();
        var refTest = await NewRefTestAsync(db, ct);
        var otherId = Guid.NewGuid();
        static string PayloadFor(Guid id) => $$"""{"refTestId":"{{id}}"}""";

        Guid invitationJobId, legacyJobId;
        await using (var seeder = db.CreateContext())
        {
            seeder.RefTests.Add(refTest);
            await Service(seeder).EnqueueInvitationEmailAsync(refTest, cancellationToken: ct);
            invitationJobId = (await seeder.Jobs.SingleAsync(ct)).Id;

            // Queued before Jobs.RefTestId existed: only the payload names the RefTest.
            var legacy = Job.Create(JobType.ResultEmail, PayloadFor(refTest.Id));
            legacyJobId = legacy.Id;
            seeder.Jobs.AddRange(
                legacy,
                Job.Create(JobType.ResultEmail, PayloadFor(otherId), refTestId: otherId),
                Job.Create(JobType.RefTestExpiration, PayloadFor(otherId)));
            await seeder.SaveChangesAsync(ct);
        }

        await using (var context = db.CreateContext())
            await Service(context).CancelPendingJobsForRefTestAsync(refTest.Id, cancellationToken: ct);

        await using var observer = db.CreateContext();
        var jobs = await observer.Jobs.ToListAsync(ct);
        Assert.Equal(refTest.Id, jobs.Single(j => j.Id == invitationJobId).RefTestId);
        Assert.Equal(
            new[] { invitationJobId, legacyJobId }.Order(),
            jobs.Where(j => j.Status == JobStatus.Cancelled).Select(j => j.Id).Order());
        Assert.Equal(2, jobs.Count(j => j.Status == JobStatus.Pending));
    }
}
