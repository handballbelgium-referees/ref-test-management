using System.Reflection;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.Privacy.Events;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Domain.Security;
using Handball.Belgium.RefTestManagement.Hosting.BackgroundServices;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class MailboxReviewWithdrawalTests
{
    private const string Address = "withdraw@example.invalid";
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly DateTime _now = DateTime.UtcNow;
    private readonly EphemeralDataProtectionProvider _keys = new();
    private readonly List<Guid> _published = [];

    private static IDbContextFactory<RefTestManagementContext> Audited(TemplateDatabase database,
        params IInterceptor[] interceptors) =>
        database.Factory([new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions()),
            .. interceptors]);

    private PrivacyWithdrawalRequestService Requests(RefTestManagementContext db) =>
        new(db, new JobEnqueueService(db, new RefTestInvitationTokenProtection(_keys),
                NullLogger<JobEnqueueService>.Instance),
            new PersonalDataExportKeyProtection(_keys), new RefTestSessionTokenService(_keys, TimeProvider.System),
            new(), new(), NullLogger<PrivacyWithdrawalRequestService>.Instance);

    private async Task<RefTest[]> SeedAsync(TemplateDatabase database, int count)
    {
        var title = RefTestTitle.Create("Fixture");
        var exams = Enumerable.Range(0, count).Select(_ => RefTest.Create(title.Id, "Synthetic", "Entry", Address,
            1, 15, ["q"], false, false, now: _now)).ToArray();
        await using var db = await Audited(database).CreateDbContextAsync(Ct);
        db.Add(title);
        db.AddRange(exams);
        await db.SaveChangesAsync(Ct);
        return exams;
    }

    private async Task ConfirmMailboxAsync(TemplateDatabase database, int count)
    {
        var key = TokenService.GenerateBase64Url(32);
        var hash = PrivacyWithdrawalChallenge.HashNormalizedEmail(PrivacyWithdrawalChallenge.NormalizeEmail(Address));
        var challenge = PrivacyWithdrawalChallenge.Create(Address, hash, key, new PersonalDataExportKeyProtection(_keys)
            .Protect(key), _now, _now.AddHours(1), count);
        await using var db = await Audited(database).CreateDbContextAsync(Ct);
        db.Add(challenge);
        await db.SaveChangesAsync(Ct);
        Assert.True(await Requests(db).ConfirmAsync(key, Ct));
    }

    private async Task ConfirmIndividualAsync(TemplateDatabase database, RefTest exam)
    {
        await using var db = await Audited(database).CreateDbContextAsync(Ct);
        Assert.True(await Requests(db).RequestForParticipantAsync(exam.GetIssuedToken(), Ct));
    }

    private async Task ProcessAsync(TemplateDatabase database, Func<Task>? afterFirstPublication = null,
        params IInterceptor[] interceptors)
    {
        var factory = Audited(database, interceptors);
        var subscriptions = DispatchProxy.Create<IRefTestSubscriptionService, PrivacyWithdrawalPipelineTests.RecordingSubscriptionProxy>();
        ((PrivacyWithdrawalPipelineTests.RecordingSubscriptionProxy)(object)subscriptions).OnAnonymized = async id =>
        {
            await using var read = await database.Factory().CreateDbContextAsync(Ct);
            Assert.True(await read.RefTests.AnyAsync(t => t.Id == id && t.IsAnonymized, Ct));
            _published.Add(id);
            if (_published.Count == 1 && afterFirstPublication is not null) await afterFirstPublication();
        };
        var services = new ServiceCollection();
        services.AddScoped(_ => factory.CreateDbContext());
        services.AddScoped<IRefTestPrivacyErasureService, RefTestPrivacyErasureService>();
        services.AddSingleton(subscriptions);
        using var provider = services.BuildServiceProvider();
        var handler = new PrivacyWithdrawalBatchJobHandler(provider.GetRequiredService<IServiceScopeFactory>(),
            NullLogger<PrivacyWithdrawalBatchJobHandler>.Instance);
        await using var queue = await database.Factory().CreateDbContextAsync(Ct);
        var jobs = await queue.Jobs.Where(j => j.JobType == JobType.PrivacyWithdrawalBatch &&
            j.Status == JobStatus.Pending).ToListAsync(Ct);
        Assert.NotEmpty(jobs);
        foreach (var job in jobs)
        {
            job.MarkAsProcessing(TimeSpan.FromMinutes(5));
            await queue.SaveChangesAsync(Ct);
            await handler.HandleAsync(job, Ct);
            job.MarkAsCompleted();
            await queue.SaveChangesAsync(Ct);
        }
    }

    private async Task CleanupAsync(TemplateDatabase database)
    {
        await using var db = await Audited(database).CreateDbContextAsync(Ct);
        await PrivacyWithdrawalCleanupService.RunCleanupCycleAsync(db, Requests(db), DateTime.UtcNow,
            NullLogger<PrivacyWithdrawalCleanupService>.Instance, Ct);
    }

    private static async Task DisputeAsync(TemplateDatabase database)
    {
        await using var db = await Audited(database).CreateDbContextAsync(Ct);
        await MailboxReviewDecisionTests.CommitAsync(db, async () =>
        {
            var decision = await MailboxReviewService.StageAsync(db, Address, DateTime.UtcNow, Ct, MailboxReviewReason.Dispute);
            Assert.NotNull(decision.RequirementId);
        }, Ct);
    }

    private async Task AddConflictAsync(TemplateDatabase database)
    {
        // Simulate legacy evidence first visible to the last transactional check.
        await using var db = await database.Factory().CreateDbContextAsync(Ct);
        var group = ParticipantGroup.Create("Legacy", _now);
        group.Add(1, ParticipantContact.Create("Other", "Entry", Address), true, false, _now);
        db.Add(group);
        await db.SaveChangesAsync(Ct);
    }

    private static void AssertHeld(PrivacyWithdrawalBatchTarget target, Guid requirementId)
    {
        Assert.Equal(requirementId, target.MailboxReviewRequirementId);
        Assert.NotNull(target.HeldAtUtc);
        Assert.Null(target.CompletedAt);
        Assert.Null(target.PrivatelyHandledAtUtc);
        Assert.Null(target.RetryExhaustedAt);
        Assert.Null(target.NextAttemptAt);
        Assert.Null(target.FailureCode);
        Assert.Equal(0, target.AttemptCount);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OneTargetDoesNotProveIndividualAuthorityAndAReviewIsNotAFailure(bool legacy)
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct, concurrent: true);
        var db = database.Db;
        var exam = Assert.Single(await SeedAsync(database, 1));
        if (legacy)
        {
            var batch = PrivacyWithdrawalBatch.Create(_now, 1);
            var target = PrivacyWithdrawalBatchTarget.Create(batch.Id, exam.Id);
            var job = Job.Create(JobType.PrivacyWithdrawalBatch,
                JsonSerializer.Serialize(new PrivacyWithdrawalBatchPayload(batch.Id), JsonSerializerOptions.Web),
                privacyWithdrawalBatchId: batch.Id);
            batch.MarkJobEnqueued(job.Id);
            db.AddRange(batch, target, job);
            await db.SaveChangesAsync(Ct);
            db.ChangeTracker.Clear();
            await ProcessAsync(database);
        }
        else
        {
            await ConfirmMailboxAsync(database, 1);
            var barrier = new AfterClaim(() => AddConflictAsync(database));
            await ProcessAsync(database, null, barrier);
            Assert.True(barrier.Triggered);
        }
        await CleanupAsync(database);
        var marker = await db.MailboxReviewRequirements.SingleAsync(Ct);
        var pending = await db.PrivacyWithdrawalBatchTargets.SingleAsync(Ct);
        Assert.Equal(legacy ? PrivacyWithdrawalAuthority.UnknownLegacy : PrivacyWithdrawalAuthority.Mailbox, pending.Authority);
        AssertHeld(pending, marker.Id);
        Assert.Null((await db.PrivacyWithdrawalBatches.SingleAsync(Ct)).CompletedAt);
        Assert.Equal(JobStatus.Completed, (await db.Jobs.SingleAsync(Ct)).Status);
        Assert.False(await db.RefTests.AnyAsync(t => t.IsAnonymized, Ct));
        Assert.Empty(_published);
        Assert.False(await db.AuditEvents.AnyAsync(e => e.Type == PrivacyWithdrawalBatchCompletedEvent.EventType, Ct));
    }

    private sealed class AfterClaim(Func<Task> competingWrite) : SaveChangesInterceptor
    {
        internal bool Triggered { get; private set; }

        public override async ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (!Triggered && eventData.Context!.ChangeTracker.Entries<PrivacyWithdrawalBatchTarget>()
                .Any(e => e.Entity.AttemptCount == 1 && e.Entity.ErasureStartedAt.HasValue))
            {
                Triggered = true;
                await competingWrite();
            }
            return result;
        }
    }

    [Fact]
    public async Task LateDisputeLeavesCommittedWorkIntactAndOnlyTheVerifiedExamCanTakeOverItsHeldTarget()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct, concurrent: true);
        var db = database.Db;
        var exams = await SeedAsync(database, 3);
        await ConfirmMailboxAsync(database, 3);
        await ProcessAsync(database, () => DisputeAsync(database));
        var completed = Assert.Single(_published);
        var reviewId = await db.MailboxReviewRequirements.Select(r => r.Id).SingleAsync(Ct);
        var targets = await db.PrivacyWithdrawalBatchTargets.AsNoTracking().ToListAsync(Ct);
        Assert.Equal(3, targets.Count);
        Assert.NotNull(Assert.Single(targets, t => t.RefTestId == completed).CompletedAt);
        Assert.All(targets.Where(t => t.RefTestId != completed), t => AssertHeld(t, reviewId));
        await CleanupAsync(database);
        Assert.False(await db.Jobs.AnyAsync(j => j.Status == JobStatus.Pending, Ct));

        var survivors = exams.Where(e => e.Id != completed).ToArray();
        var promoted = survivors[0];
        var untouched = survivors[1];
        await ConfirmIndividualAsync(database, promoted);
        await ConfirmIndividualAsync(database, promoted);
        Assert.Equal(1, await db.Jobs.CountAsync(j => j.Status == JobStatus.Pending, Ct));
        Assert.Equal(1, await db.PrivacyWithdrawalBatches.CountAsync(Ct));
        await ProcessAsync(database);
        Assert.Equal([completed, promoted.Id], _published);
        var current = await db.PrivacyWithdrawalBatchTargets.AsNoTracking().ToListAsync(Ct);
        Assert.Equal(3, current.Count);
        var direct = Assert.Single(current, t => t.RefTestId == promoted.Id);
        Assert.Equal(PrivacyWithdrawalAuthority.SingleExam, direct.Authority);
        Assert.NotNull(direct.CompletedAt);
        Assert.Null(direct.HeldAtUtc);
        var last = Assert.Single(current, t => t.RefTestId == untouched.Id);
        AssertHeld(last, reviewId);
        Assert.False((await db.RefTests.SingleAsync(t => t.Id == untouched.Id, Ct)).IsAnonymized);

        // A private resolution cannot be counted as worker success or replayed after clearance.
        var privateTarget = await db.PrivacyWithdrawalBatchTargets.SingleAsync(t => t.Id == last.Id, Ct);
        Assert.True(privateTarget.MarkPrivatelyHandled(DateTime.UtcNow));
        await db.SaveChangesAsync(Ct);
        var review = await db.MailboxReviewRequirements.SingleAsync(Ct);
        review.Clear(DateTime.UtcNow);
        db.Remove(review);
        await db.SaveChangesAsync(Ct);
        await CleanupAsync(database);
        var done = await db.AuditEvents.SingleAsync(e => e.Type == PrivacyWithdrawalBatchCompletedEvent.EventType, Ct);
        using var counts = JsonDocument.Parse(done.Data!);
        Assert.Equal(2, counts.RootElement.GetProperty("completedTargetCount").GetInt32());
        Assert.Equal(1, counts.RootElement.GetProperty("privatelyHandledTargetCount").GetInt32());
        Assert.Equal(0, counts.RootElement.GetProperty("exhaustedTargetCount").GetInt32());
        Assert.False(await db.Jobs.AnyAsync(j => j.Status == JobStatus.Pending, Ct));
        Assert.False(await db.PrivacyWithdrawalBatchTargets.AnyAsync(Ct));
        Assert.Equal(2, await db.RefTests.CountAsync(t => t.IsAnonymized, Ct));
        Assert.Equal(2, _published.Count);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task DirectAndBulkClaimsNeverDuplicateOrDowngradeAnIndividualTarget(bool directFirst)
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var db = database.Db;
        var exams = await SeedAsync(database, 2);
        if (directFirst) await ConfirmIndividualAsync(database, exams[0]);
        await ConfirmMailboxAsync(database, 2);
        if (!directFirst) await ConfirmIndividualAsync(database, exams[0]);
        Assert.Equal(2, await db.PrivacyWithdrawalBatchTargets.CountAsync(Ct));
        var group = ParticipantGroup.Create("Current", _now);
        group.Add(1, ParticipantContact.Create("Synthetic", "Entry", Address), true, false, _now);
        var session = ExamSession.Create(Guid.NewGuid(), "Fixture", exams[0].TitleId,
            new ExamSessionSettings(1, 15, ExamQuestionSelection.SharedRandom, [], ["q"], false, false, null), _now);
        var entry = session.AddEntry(session.CreationRequestId, Guid.NewGuid(), 1, _now);
        entry.RecordFailure(ExamEntryFailure.Invitation, "retry-marker",
            TokenService.HashBytes(PrivacyWithdrawalChallenge.NormalizeEmail(Address)), _now);
        var receipt = session.ConfirmSubmission(session.CreationRequestId, ExamSessionOperation.Create, [entry], _now);
        db.AddRange(group, session, entry, receipt);
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        await DisputeAsync(database);
        await ProcessAsync(database);
        Assert.Equal(exams[0].Id, Assert.Single(_published));
        var targets = await db.PrivacyWithdrawalBatchTargets.ToListAsync(Ct);
        var direct = Assert.Single(targets, t => t.RefTestId == exams[0].Id);
        Assert.Equal(PrivacyWithdrawalAuthority.SingleExam, direct.Authority);
        Assert.NotNull(direct.CompletedAt);
        var held = Assert.Single(targets, t => t.RefTestId == exams[1].Id);
        Assert.Equal(PrivacyWithdrawalAuthority.Mailbox, held.Authority);
        AssertHeld(held, await db.MailboxReviewRequirements.Select(r => r.Id).SingleAsync(Ct));
        Assert.Equal(exams[0].Id, await db.RefTests.Where(t => t.IsAnonymized).Select(t => t.Id).SingleAsync(Ct));
        Assert.True(await db.ParticipantGroupMembers.AnyAsync(Ct));
        Assert.NotNull((await db.ExamSessionEntries.SingleAsync(Ct)).ProtectedMatch);
    }

    [Fact]
    public async Task ANewCredentialCannotUnlinkAnExhaustedPrivateObligationOrReviveItsOldJob()
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct);
        var db = database.Db;
        var exam = Assert.Single(await SeedAsync(database, 1));
        await ConfirmMailboxAsync(database, 1);
        var old = await db.PrivacyWithdrawalBatchTargets.SingleAsync(Ct);
        // Use an instant exactly representable by all four timestamp columns.
        var attempted = _now.AddTicks(-(_now.Ticks % TimeSpan.TicksPerSecond));
        for (var i = 0; i < PrivacyWithdrawalBatchTarget.MaximumAttempts; i++)
        {
            Assert.True(old.TryStartAttempt(attempted));
            Assert.True(old.RecordProcessingFailure(attempted));
            attempted = old.NextAttemptAt ?? attempted;
        }
        Assert.NotNull(old.RetryExhaustedAt);
        var failed = await db.Jobs.SingleAsync(Ct);
        failed.MarkAsPermanentlyFailed("Simulated terminal job.");
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        await DisputeAsync(database);
        var reviewId = await db.MailboxReviewRequirements.Select(m => m.Id).SingleAsync(Ct);
        await CleanupAsync(database);
        Assert.False(await db.Jobs.AnyAsync(j => j.Status == JobStatus.Pending, Ct));
        await ConfirmIndividualAsync(database, exam);
        await ConfirmIndividualAsync(database, exam);
        var independent = await db.PrivacyWithdrawalBatchTargets.AsNoTracking().SingleAsync(t => t.Id != old.Id, Ct);
        Assert.NotEqual(old.BatchId, independent.BatchId);
        Assert.Equal(PrivacyWithdrawalAuthority.SingleExam, independent.Authority);
        Assert.Equal(0, independent.AttemptCount);
        Assert.Equal(1, await db.Jobs.CountAsync(j => j.Status == JobStatus.Pending, Ct));
        await ProcessAsync(database);
        Assert.Equal(exam.Id, Assert.Single(_published));
        await CleanupAsync(database);
        var unresolved = await db.PrivacyWithdrawalBatchTargets.SingleAsync(Ct);
        Assert.Equal(old.Id, unresolved.Id);
        Assert.Equal(PrivacyWithdrawalAuthority.Mailbox, unresolved.Authority);
        Assert.Equal(old.AttemptCount, unresolved.AttemptCount);
        Assert.Equal(old.RetryExhaustedAt, unresolved.RetryExhaustedAt);
        Assert.NotNull(unresolved.HeldAtUtc);
        Assert.Equal(reviewId, unresolved.MailboxReviewRequirementId);
        Assert.Null(unresolved.CompletedAt);
        Assert.Null(unresolved.PrivatelyHandledAtUtc);
        Assert.Equal(JobStatus.Failed, (await db.Jobs.SingleAsync(j => j.Id == failed.Id, Ct)).Status);
        Assert.False(await db.Jobs.AnyAsync(j => j.Status == JobStatus.Pending, Ct));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(false, 2)]
    [InlineData(true, 1)]
    public async Task InterruptedErasureCannotCommitPartialDataOrReuseAnObsoleteClaim(bool conflict, int save)
    {
        await using var database = await TemplateDatabase.OpenAsync(Ct, concurrent: true);
        var db = database.Db;
        await SeedAsync(database, 1);
        await ConfirmMailboxAsync(database, 1);
        if (conflict) await AddConflictAsync(database);
        var target = await db.PrivacyWithdrawalBatchTargets.SingleAsync(Ct);
        Assert.True(target.TryStartAttempt(_now));
        Assert.True(target.MarkErasureStarted(_now));
        await db.SaveChangesAsync(Ct);
        db.ChangeTracker.Clear();
        var events = await db.AuditEvents.CountAsync(Ct);
        await using var failed = await Audited(database, new CrashAfterSave(save)).CreateDbContextAsync(Ct);
        var exam = await failed.RefTests.SingleAsync(Ct);
        var claim = await failed.PrivacyWithdrawalBatchTargets.SingleAsync(Ct);
        await Assert.ThrowsAsync<InterruptedWrite>(() =>
            new RefTestPrivacyErasureService(failed).EraseWithdrawalAsync(exam, claim, Ct));
        Assert.False(await db.RefTests.AnyAsync(t => t.IsAnonymized, Ct));
        Assert.False(await db.MailboxReviewRequirements.AnyAsync(Ct));
        Assert.Equal(events, await db.AuditEvents.CountAsync(Ct));
        var unchanged = await db.PrivacyWithdrawalBatchTargets.AsNoTracking().SingleAsync(Ct);
        Assert.Null(unchanged.HeldAtUtc);
        Assert.Null(unchanged.CompletedAt);
        Assert.Equal(target.Version, unchanged.Version);

        await using var stale = await Audited(database).CreateDbContextAsync(Ct);
        var selected = await stale.RefTests.SingleAsync(Ct);
        var selectedTarget = await stale.PrivacyWithdrawalBatchTargets.SingleAsync(Ct);
        await DisputeAsync(database);
        Assert.False(await new RefTestPrivacyErasureService(stale).EraseWithdrawalAsync(selected, selectedTarget, Ct));
        await ProcessAsync(database);
        var held = await db.PrivacyWithdrawalBatchTargets.SingleAsync(Ct);
        AssertHeld(held, await db.MailboxReviewRequirements.Select(m => m.Id).SingleAsync(Ct));
        Assert.False(await db.RefTests.AnyAsync(t => t.IsAnonymized, Ct));
        Assert.Empty(_published);
    }

    private sealed class InterruptedWrite : Exception { }

    private sealed class CrashAfterSave(int save) : SaveChangesInterceptor
    {
        private int _calls;

        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            Assert.NotNull(eventData.Context!.Database.CurrentTransaction);
            if (++_calls == save) throw new InterruptedWrite();
            return ValueTask.FromResult(result);
        }
    }
}
