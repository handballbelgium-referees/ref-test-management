using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Hosting;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class PublicationUpgradeTests
{
    private static readonly DateTime Start = new(2027, 1, 1, 10, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Finish = Start.AddMinutes(2);
    private static readonly DateTime Cutover = Start.AddMinutes(5);
    private static readonly ScoringPolicy Scoring = new(new(80, 1, -1, 0, false, false), ScoringOrigin.Upgrade, Start, 1);
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RuntimeRefusesUninitializedRowsAndMigrationRunsScoringFirst()
    {
        var options = ExamSessionPersistenceTests.MigrationOptions();
        await using var db = new RefTestManagementContext(options);
        await PrepareAsync(db);
        var services = new ServiceCollection();
        services.AddSingleton<IDbContextFactory<RefTestManagementContext>>(new Factory(options, db));
        await using var host = services.BuildServiceProvider();
        await host.EnsurePublicationReadyAsync(Cancellation);
        await host.MigrateRefTestManagementDatabase(Cancellation, initializePublication: true);
        var completion = Assert.Single(await db.AuditEvents.ToListAsync(Cancellation));
        Assert.Equal("MailboxReviewReconciled", completion.Type);
        Assert.Equal("mailbox-review-initialization", completion.StreamId);
        Assert.Equal("System", completion.ActorName);
        Assert.Empty(completion.ActorEmail);
        Assert.Null(completion.Data);
        Assert.Null(completion.Headers);

        var title = RefTestTitle.Create("Migration");
        var pending = Attempt(title, legacy: true);
        db.AddRange(title, pending);
        await db.SaveChangesAsync(Cancellation);
        db.ChangeTracker.Clear();
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() => host.EnsurePublicationReadyAsync(Cancellation));
        Assert.Contains("--initialize-publication", error.Message);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            host.MigrateRefTestManagementDatabase(Cancellation, initializePublication: true));
        Assert.Null((await db.RefTests.AsNoTracking().SingleAsync(Cancellation)).PublicationPolicy);

        await host.MigrateRefTestManagementDatabase(Cancellation, Scoring, initializePublication: true);
        await host.EnsureScoringReadyAsync(Cancellation);
        await host.EnsurePublicationReadyAsync(Cancellation);
        var row = await db.RefTests.AsNoTracking().SingleAsync(Cancellation);
        Assert.Equal(Scoring, row.ScoringPolicy);
        Assert.Equal(RefTestPublicationDefaults.Rules(false), row.PublicationPolicy?.Rules);
        Assert.Null(row.PublicationState);
    }

    [Fact]
    public async Task MixedSittingRollsBackOnInterruptionAndAdoptsEachCompletionOnceWithoutMail()
    {
        var fault = new InterruptOnce();
        var options = new DbContextOptionsBuilder<RefTestManagementContext>(ExamSessionPersistenceTests.MigrationOptions())
            .AddInterceptors(fault).Options;
        await using var db = new RefTestManagementContext(options);
        await PrepareAsync(db);

        var title = RefTestTitle.Create("Mixed");
        var delivered = Attempt(title, legacy: true);
        var unsent = Attempt(title);
        var running = Attempt(title);
        var excluded = Attempt(title);
        var session = CreateSession(db, title, delivered, unsent, running, excluded);
        Complete(delivered);
        delivered.SendResults(Finish);
        Complete(unsent);
        Begin(running);
        session.LockRoster(Start);
        db.ExamSessionEntries.Local.Single(e => e.Id == excluded.ExamSessionEntryId)
            .Exclude(ExamEntryDisposition.Withdrawn, Finish);
        var withdrawn = Attempt(title);
        withdrawn.Anonymize(Start);
        db.AddRange(title, withdrawn);
        await db.SaveChangesAsync(Cancellation);
        db.ChangeTracker.Clear();

        fault.Armed = true;
        var error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PublicationUpgrade.InitializeAsync(db, Cutover, Cancellation));
        Assert.Equal("Interrupted", error.Message);
        db.ChangeTracker.Clear();
        Assert.Null((await db.ExamSessions.SingleAsync(Cancellation)).Settings.PublicationPolicy);
        Assert.False(await db.RefTests.AnyAsync(t => t.PublicationPolicy != null, Cancellation));
        Assert.Empty(await db.AuditEvents.ToListAsync(Cancellation));

        await PublicationUpgrade.InitializeAsync(db, Cutover.AddMilliseconds(500), Cancellation);
        await PublicationUpgrade.EnsureReadyAsync(db, Cancellation);
        db.ChangeTracker.Clear();
        var rows = await db.RefTests.ToDictionaryAsync(t => t.Id, Cancellation);
        Assert.Equal(5, rows.Count);
        Assert.Null(rows[excluded.Id].PublicationPolicy);
        Assert.Null(rows[withdrawn.Id].PublicationPolicy);
        var adopted = await db.ExamSessions.SingleAsync(Cancellation);
        Assert.Equal(session.Id, adopted.Id);
        Assert.Equal(Start, adopted.RosterLockedAtUtc);
        Assert.Equal(session.Settings.Schedule!.StartBeforeUtc, adopted.NextPublicationCheckUtc);
        Assert.True(adopted.AnswerKeyExposed);
        Assert.Equal(1, adopted.PublicationCycle);
        Assert.Null(adopted.PublicationClosedAtUtc);
        var defaults = RefTestPublicationDefaults.Adopt(true, false, Cutover);
        Assert.Equal(defaults, adopted.Settings.PublicationPolicy);
        var active = rows[running.Id];
        Assert.Equal(defaults, active.PublicationPolicy);
        Assert.Equal(RefTestStatus.InProgress, active.Status);
        Assert.Equal(running.StartedAt, active.StartedAt);
        Assert.Equal(running.MaxTimeInMinutes, active.MaxTimeInMinutes);
        Assert.Null(active.PublicationKey);

        var prior = rows[delivered.Id];
        Assert.Null(prior.CompletionId);
        Assert.Null(prior.Passed);
        Assert.Null(prior.ScoringPolicy);
        Assert.Equal(delivered.Percentage, prior.Percentage);
        Assert.NotNull(prior.PublicationKey);
        Assert.NotEqual(Guid.Empty, prior.PublicationKey);
        var stamp = new PublicationStamp(Cutover, PublicationTrigger.Adoption, 1);
        Assert.Equal(new PublicationState(prior.PublicationKey.Value, stamp, stamp), prior.PublicationState);
        Assert.Equal(delivered.ResultsSentAt, prior.ResultsSentAt);
        var held = rows[unsent.Id];
        Assert.Equal(unsent.CompletionId, held.PublicationKey);
        Assert.Equal(unsent.Passed, held.Passed);
        Assert.Equal(RefTestPublicationDefaults.Adopt(true, true, Cutover), held.PublicationPolicy);
        Assert.Equal(new PublicationState(unsent.CompletionId!.Value, stamp), held.PublicationState);
        Assert.False(held.PublicationNeedsReview);

        // A later score email is not fresh evidence that a review was ever delivered.
        held.SendResults(Cutover.AddMinutes(1));
        await db.SaveChangesAsync(Cancellation);
        await PublicationUpgrade.InitializeAsync(db, Cutover.AddDays(1), Cancellation);
        db.ChangeTracker.Clear();
        var replay = await db.RefTests.ToDictionaryAsync(t => t.Id, Cancellation);
        Assert.Equal(prior.PublicationState, replay[delivered.Id].PublicationState);
        Assert.Equal(held.PublicationState, replay[unsent.Id].PublicationState);
        Assert.Equal(adopted.PublicationRevision, (await db.ExamSessions.SingleAsync(Cancellation)).PublicationRevision);
        var audit = await db.AuditEvents.SingleAsync(Cancellation);
        Assert.Equal("PublicationUpgrade", audit.Type);
        Assert.Contains("\"attemptCount\":3", audit.Data);
        Assert.Contains("\"reviewCount\":1", audit.Data);
        Assert.DoesNotContain(prior.PublicationKey.Value.ToString(), audit.Data);
        Assert.Empty(await db.Jobs.ToListAsync(Cancellation));
        Assert.Empty(await db.ResultDeliveryIntents.ToListAsync(Cancellation));
    }

    [Fact]
    public async Task BrokenStampPreventsStartupAndRecoveryWithoutRewritingDecisions()
    {
        await using var db = new RefTestManagementContext(ExamSessionPersistenceTests.MigrationOptions());
        await PrepareAsync(db);
        var title = RefTestTitle.Create("Readiness");
        var broken = Attempt(title, legacy: true);
        var preserved = Attempt(title);
        Complete(broken);
        Complete(preserved);
        preserved.SendResults(Finish);
        db.AddRange(title, broken, preserved);
        await db.SaveChangesAsync(Cancellation);
        await PublicationUpgrade.InitializeAsync(db, Cutover, Cancellation);
        db.ChangeTracker.Clear();
        var existing = await db.RefTests.SingleAsync(t => t.Id == broken.Id, Cancellation);
        var prior = await db.RefTests.SingleAsync(t => t.Id == preserved.Id, Cancellation);
        Assert.NotNull(existing.PublicationKey);
        Assert.Equal(Cutover, existing.ScorePublishedAtUtc);
        db.Entry(existing).Property(t => t.ScorePublicationTrigger).CurrentValue = null;
        var pending = Attempt(title);
        db.Add(pending);
        await db.SaveChangesAsync(Cancellation);
        db.ChangeTracker.Clear();

        // The extra pending row is filled inside the transaction. The broken stamp must still abort it.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            PublicationUpgrade.InitializeAsync(db, Cutover.AddDays(1), Cancellation));
        db.ChangeTracker.Clear();
        var rows = await db.RefTests.ToDictionaryAsync(t => t.Id, Cancellation);
        Assert.Null(rows[pending.Id].PublicationPolicy);
        Assert.Null(rows[broken.Id].ScorePublicationTrigger);
        Assert.Equal(prior.PublicationState, rows[preserved.Id].PublicationState);
        Assert.Single(await db.AuditEvents.ToListAsync(Cancellation));

        rows[pending.Id].FreezePublication(RefTestPublicationDefaults.Freeze(false, Cutover));
        await db.SaveChangesAsync(Cancellation);
        db.ChangeTracker.Clear();
        await Assert.ThrowsAsync<InvalidOperationException>(() => PublicationUpgrade.EnsureReadyAsync(db, Cancellation));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SoleWithdrawnRecipientLeavesOnlyAnExposureWarning(bool delivered)
    {
        await using var db = new RefTestManagementContext(ExamSessionPersistenceTests.MigrationOptions());
        await PrepareAsync(db);
        var title = RefTestTitle.Create("Withdrawal");
        var attempt = Attempt(title);
        CreateSession(db, title, attempt);
        Complete(attempt);
        attempt.SendResults(delivered ? Finish : Finish.AddSeconds(-1));
        db.ExamSessionEntries.Local.Single().Exclude(ExamEntryDisposition.Withdrawn, Finish);
        attempt.Anonymize(Cutover);
        db.Add(title);
        await db.SaveChangesAsync(Cancellation);
        await PublicationUpgrade.InitializeAsync(db, Cutover, Cancellation);
        await PublicationUpgrade.InitializeAsync(db, Cutover.AddDays(1), Cancellation);
        db.ChangeTracker.Clear();

        var withdrawn = await db.RefTests.SingleAsync(Cancellation);
        Assert.True(withdrawn.IsAnonymized);
        Assert.Null(withdrawn.PublicationPolicy);
        Assert.Null(withdrawn.PublicationKey);
        Assert.Null(withdrawn.ReviewPublishedAtUtc);
        Assert.Equal(delivered, (await db.ExamSessions.SingleAsync(Cancellation)).AnswerKeyExposed);
        Assert.Empty(await db.ResultDeliveryIntents.ToListAsync(Cancellation));
        Assert.Empty(await db.Jobs.ToListAsync(Cancellation));
        Assert.Single(await db.AuditEvents.ToListAsync(Cancellation));
    }

    [Fact]
    public async Task InconsistentDeliveryTimesRemainHeldAndExistingManualPolicyIsPreserved()
    {
        await using var db = new RefTestManagementContext(ExamSessionPersistenceTests.MigrationOptions());
        await PrepareAsync(db);
        var title = RefTestTitle.Create("Recovery");
        var early = Attempt(title);
        var future = Attempt(title);
        var confirmed = Attempt(title);
        var manual = new PublicationPolicy(new(PublicationMode.Manual, PublicationMode.Manual),
            false, PublicationOrigin.Override, Start, 1);
        confirmed.FreezePublication(manual);
        Complete(confirmed);
        confirmed.ApplyPublication(new PublicationState(confirmed.CompletionId!.Value));
        Complete(early);
        early.SendResults(Finish.AddSeconds(-1));
        Complete(future);
        future.SendResults(Cutover.AddSeconds(1));
        db.AddRange(title, early, future, confirmed);
        await db.SaveChangesAsync(Cancellation);
        db.ChangeTracker.Clear();

        await PublicationUpgrade.InitializeAsync(db, Cutover, Cancellation);
        await PublicationUpgrade.InitializeAsync(db, Cutover.AddHours(1), Cancellation);
        db.ChangeTracker.Clear();
        var rows = await db.RefTests.ToDictionaryAsync(t => t.Id, Cancellation);
        Assert.Equal(manual, rows[confirmed.Id].PublicationPolicy);
        Assert.Equal(PublicationContent.None, rows[confirmed.Id].PublicationState?.Content);
        foreach (var original in new[] { early, future })
        {
            var held = rows[original.Id];
            Assert.Equal(PublicationContent.Score, held.PublicationState?.Content);
            Assert.Equal(original.CompletionId, held.PublicationKey);
            Assert.True(held.PublicationNeedsReview);
        }
        var audit = await db.AuditEvents.SingleAsync(Cancellation);
        Assert.Contains("\"ambiguousCount\":2", audit.Data);
        Assert.Empty(await db.ResultDeliveryIntents.ToListAsync(Cancellation));
    }

    private static async Task PrepareAsync(RefTestManagementContext db)
    {
        if (db.Database.IsSqlite())
            await db.Database.OpenConnectionAsync(Cancellation);
        await db.Database.MigrateAsync(Cancellation);
    }

    private static RefTest Attempt(RefTestTitle title, bool legacy = false) =>
        RefTest.Create(title.Id, "Synthetic", "Fixture", "fixture@example.invalid", 1, 20, ["q"], true, true,
            now: Start, scoringPolicy: legacy ? null : Scoring);

    private static void Begin(RefTest attempt)
    {
        attempt.AcceptPrivacyNotice("v1", Start);
        attempt.Start("v1", Start);
    }

    private static void Complete(RefTest attempt)
    {
        Begin(attempt);
        attempt.Complete(0, 0, 1, 0, [], ["q"], [], now: Finish);
    }

    private static ExamSession CreateSession(RefTestManagementContext db, RefTestTitle title, params RefTest[] attempts)
    {
        var id = Guid.NewGuid();
        var schedule = new RefTestSchedule(InvitationMode.AsSoonAsEligible, null, Start, Start.AddHours(2), "UTC");
        var session = ExamSession.Create(id, "Session", title.Id,
            new ExamSessionSettings(1, 20, ExamQuestionSelection.SharedRandom, [], ["q"], true, true, Start,
                schedule, scoringPolicy: Scoring), Start);
        var rows = new List<ExamSessionEntry>();
        foreach (var attempt in attempts)
        {
            var entry = session.AddEntry(id, Guid.NewGuid(), rows.Count + 1, Start);
            entry.LinkAttempt(attempt, Start);
            rows.Add(entry);
            db.Add(attempt);
        }
        db.ExamSessionEntries.AddRange(rows);
        db.AddRange(session, session.ConfirmSubmission(id, ExamSessionOperation.Create, rows, Start));
        return session;
    }

    private sealed class InterruptOnce : SaveChangesInterceptor
    {
        public bool Armed { get; set; }
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (!Armed)
                return new(result);
            Armed = false;
            throw new InvalidOperationException("Interrupted");
        }
    }

    private sealed class Factory(DbContextOptions<RefTestManagementContext> options, RefTestManagementContext db)
        : IDbContextFactory<RefTestManagementContext>
    {
        public RefTestManagementContext CreateDbContext()
        {
            var context = new RefTestManagementContext(options);
            if (db.Database.IsSqlite())
                context.Database.SetDbConnection(db.Database.GetDbConnection());
            return context;
        }
    }
}
