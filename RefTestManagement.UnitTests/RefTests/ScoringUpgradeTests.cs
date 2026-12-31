using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Hosting;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ScoringUpgradeTests
{
    private static readonly DateTime Now = new(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private static readonly ScoringPolicy Policy = new(new(80, 1, -1, 0, false, false), ScoringOrigin.Upgrade, Now, 1);
    private static readonly ScoringPolicy Existing = new(new(70, 1, -1, 0, false, true), ScoringOrigin.Override, Now, 1);
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public void AdoptionRequiresAnExplicitValidValueForEverySetting()
    {
        var config = new ConfigurationBuilder().AddInMemoryCollection().Build();
        Assert.Throws<InvalidOperationException>(() => config.ReadScoringUpgradePolicy(Now));
        var section = config.GetSection("ScoreConfiguration");
        section["PassingPercentage"] = "80";
        section["Correct"] = "1";
        section["InCorrect"] = "-1";
        section["NotAnswered"] = "0";
        section["NegativeScore"] = "false";
        Assert.Throws<InvalidOperationException>(() => config.ReadScoringUpgradePolicy(Now));
        section["PenalizeGuessingStrategy"] = "false";
        Assert.Equal(Policy, config.ReadScoringUpgradePolicy(Now));
        section["InCorrect"] = "0";
        Assert.Throws<InvalidOperationException>(() => config.ReadScoringUpgradePolicy(Now));
        section["InCorrect"] = "unparseable";
        Assert.Throws<InvalidOperationException>(() => config.ReadScoringUpgradePolicy(Now));
    }

    [Fact]
    public async Task AdoptionIsAtomicAndProspectiveIncludingFailedAndLockedSessions()
    {
        var fault = new InterruptOnce();
        var options = new DbContextOptionsBuilder<RefTestManagementContext>(ExamSessionPersistenceTests.MigrationOptions())
            .AddInterceptors(fault).Options;
        await using var db = new RefTestManagementContext(options);
        await PrepareAsync(db);
        await ScoringPolicyUpgrade.EnsureReadyAsync(db, Cancellation);
        var title = RefTestTitle.Create("Upgrade");
        var linked = Attempt(title);
        var completed = Attempt(title);
        var mixed = Session(db, title, linked, completed);
        mixed.LockRoster(Now);
        Start(completed);
        completed.Complete(0, 0, 1, 0, [], ["q"], [], now: Now.AddMinutes(1));
        var failed = Session(db, title);
        var inherited = Attempt(title);
        Session(db, title, inherited).AdoptScoringPolicy(Existing);
        var pending = Attempt(title);
        var approval = Attempt(title, true);
        var rejected = Attempt(title, true);
        rejected.Reject("fixture");
        var expired = Attempt(title);
        expired.Expire(Now.AddDays(10));
        var withdrawn = Attempt(title);
        withdrawn.Anonymize(Now);
        db.AddRange(title, pending, approval, rejected, expired, withdrawn);
        await db.SaveChangesAsync(Cancellation);
        db.ChangeTracker.Clear();
        await Assert.ThrowsAsync<InvalidOperationException>(() => ScoringPolicyUpgrade.EnsureReadyAsync(db, Cancellation));

        fault.Armed = true;
        await Assert.ThrowsAsync<InvalidOperationException>(() => ScoringPolicyUpgrade.InitializeAsync(db, Policy, Cancellation));
        db.ChangeTracker.Clear();
        Assert.Empty(await db.AuditEvents.ToListAsync(Cancellation));
        Assert.False(await db.RefTests.AnyAsync(t => t.ScoringPolicy != null, Cancellation));
        Assert.Null((await db.ExamSessions.SingleAsync(s => s.Id == mixed.Id, Cancellation)).Settings.ScoringPolicy);

        await ScoringPolicyUpgrade.InitializeAsync(db, Policy, Cancellation);
        await ScoringPolicyUpgrade.InitializeAsync(db, Policy, Cancellation);
        db.ChangeTracker.Clear();
        var attempts = await db.RefTests.ToDictionaryAsync(t => t.Id, Cancellation);
        foreach (var t in new[] { linked, pending, approval, rejected, expired })
            Assert.Equal(Policy, attempts[t.Id].ScoringPolicy);
        Assert.Equal(Existing, attempts[inherited.Id].ScoringPolicy);
        Assert.Null(attempts[completed.Id].ScoringPolicy);
        Assert.Null(attempts[completed.Id].Passed);
        Assert.Equal(0d, attempts[completed.Id].Percentage);
        Assert.Null(attempts[withdrawn.Id].ScoringPolicy);
        var sessions = await db.ExamSessions.ToDictionaryAsync(s => s.Id, Cancellation);
        Assert.Equal(Now, sessions[mixed.Id].RosterLockedAtUtc);
        Assert.Equal(Policy, sessions[mixed.Id].Settings.ScoringPolicy);
        Assert.Equal(Policy, sessions[failed.Id].Settings.ScoringPolicy);
        var audit = await db.AuditEvents.SingleAsync(Cancellation);
        Assert.Equal("ScoringPolicyUpgrade", audit.Type);
        Assert.Contains("\"attemptCount\":6", audit.Data);
        Assert.Contains("\"sessionCount\":2", audit.Data);
        Assert.DoesNotContain("SharedQuestionIds", audit.Data);
        Assert.DoesNotContain("example.invalid", audit.Data);
        Assert.Empty(await db.Jobs.ToListAsync(Cancellation));

        Start(attempts[pending.Id]);
        await db.SaveChangesAsync(Cancellation);
        db.ChangeTracker.Clear();
        await ScoringPolicyUpgrade.EnsureReadyAsync(db, Cancellation);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RefusesRunningAttemptsOrConflictingChildValuesWithoutAnyWrites(bool running)
    {
        await using var db = new RefTestManagementContext(ExamSessionPersistenceTests.MigrationOptions());
        await PrepareAsync(db);
        var title = RefTestTitle.Create("Refusal");
        var child = Attempt(title);
        Session(db, title, child);
        if (running)
            Start(child);
        else
            child.AdoptScoringPolicy(Existing);
        var pending = Attempt(title);
        db.AddRange(title, pending);
        await db.SaveChangesAsync(Cancellation);
        await Assert.ThrowsAsync<InvalidOperationException>(() => ScoringPolicyUpgrade.InitializeAsync(db, Policy, Cancellation));
        db.ChangeTracker.Clear();
        Assert.Empty(await db.AuditEvents.ToListAsync(Cancellation));
        Assert.Null((await db.ExamSessions.SingleAsync(Cancellation)).Settings.ScoringPolicy);
        Assert.Null((await db.RefTests.SingleAsync(t => t.Id == pending.Id, Cancellation)).ScoringPolicy);
    }

    private static async Task PrepareAsync(RefTestManagementContext db)
    {
        if (db.Database.IsSqlite())
            await db.Database.OpenConnectionAsync(Cancellation);
        await db.Database.MigrateAsync(Cancellation);
    }

    private static RefTest Attempt(RefTestTitle title, bool approval = false) =>
        RefTest.Create(title.Id, "Synthetic", "Fixture", "fixture@example.invalid", 1, 20, ["q"], true, false,
            requiresApproval: approval, now: Now);

    private static void Start(RefTest attempt)
    {
        attempt.AcceptPrivacyNotice("v1", Now);
        attempt.Start("v1", Now);
    }

    private static ExamSession Session(RefTestManagementContext db, RefTestTitle title, params RefTest[] attempts)
    {
        var id = Guid.NewGuid();
        var session = ExamSession.Create(id, "Session", title.Id,
            new ExamSessionSettings(1, 20, ExamQuestionSelection.SharedRandom, [], ["q"], true, false, null), Now);
        var rows = new List<ExamSessionEntry>();
        foreach (var attempt in attempts)
        {
            var row = session.AddEntry(id, Guid.NewGuid(), rows.Count + 1, Now);
            row.LinkAttempt(attempt, Now);
            rows.Add(row);
            db.Add(attempt);
        }
        if (rows.Count == 0)
        {
            var row = session.AddEntry(id, Guid.NewGuid(), 1, Now);
            row.RecordFailure(ExamEntryFailure.Build, "synthetic", new byte[32], Now);
            rows.Add(row);
        }
        db.ExamSessionEntries.AddRange(rows);
        db.AddRange(session, session.ConfirmSubmission(id, ExamSessionOperation.Create, rows, Now));
        return session;
    }

    private sealed class InterruptOnce : SaveChangesInterceptor
    {
        public bool Armed { get; set; }
        public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result,
            CancellationToken cancellationToken = default)
        {
            if (!Armed)
                return ValueTask.FromResult(result);
            Armed = false;
            throw new InvalidOperationException("Simulated interruption before commit.");
        }
    }
}
