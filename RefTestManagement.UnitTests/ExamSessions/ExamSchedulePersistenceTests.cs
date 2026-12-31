using System.Text.Json;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Queries;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>Runs against in-memory SQLite or the isolated loopback provider selected for the rehearsal.</summary>
public sealed class ExamSchedulePersistenceTests
{
    private static readonly DateTime Created = new(2027, 3, 15, 8, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime Opens = Created.AddDays(10);
    private static readonly TimeSpan Validity = TimeSpan.FromDays(7);
    private static readonly DateTime Cutoff = Opens + Validity;
    private static readonly RefTestSchedule Window = new(
        InvitationMode.Scheduled, Created.AddHours(1), Opens, Cutoff, "Europe/Brussels", 7 * 86400);
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Upgrade_preserves_legacy_dates_statuses_and_session_settings()
    {
        await using var db = new RefTestManagementContext(ExamSessionPersistenceTests.MigrationOptions());
        if (db.Database.IsSqlite())
            await db.Database.OpenConnectionAsync(Cancellation);
        var migrator = db.GetService<IMigrator>();
        await migrator.MigrateAsync(cancellationToken: Cancellation);

        var title = RefTestTitle.Create("Legacy schedule");
        var settings = new ExamSessionSettings(1, 30, ExamQuestionSelection.SharedRandom, [], ["q"], true, false, Opens);
        // The serialized fixture must really omit the new properties, as the preceding release did.
        var oldJson = JsonSerializer.Serialize(settings);
        Assert.DoesNotContain("\"Schedule\":", oldJson, StringComparison.Ordinal);
        Assert.DoesNotContain("\"ScheduleRevision\":", oldJson, StringComparison.Ordinal);
        var sitting = ExamSession.Create(Guid.NewGuid(), "Legacy", title.Id, settings, Created);
        var immediate = Attempt(title.Id);
        var scheduled = Attempt(title.Id, Opens);
        var entry = sitting.AddEntry(sitting.CreationRequestId, Guid.NewGuid(), 1, Created);
        entry.LinkAttempt(scheduled, Created);
        var receipt = sitting.ConfirmSubmission(sitting.CreationRequestId, ExamSessionOperation.Create, [entry], Created);
        var running = Attempt(title.Id);
        running.AcceptPrivacyNotice("v1", Created);
        running.Start("v1", Created);
        var completed = Attempt(title.Id);
        completed.AcceptPrivacyNotice("v1", Created);
        completed.Start("v1", Created);
        completed.Complete(1, 1, 1, 100, ["a"], [], [], now: Created.AddMinutes(2));
        var expired = Attempt(title.Id);
        expired.Expire(Created + Validity);
        db.AddRange(title, sitting, entry, receipt, immediate, scheduled, running, completed, expired);
        await db.SaveChangesAsync(Cancellation);
        db.ChangeTracker.Clear();

        // Seed via the current model, then drop the scheduling columns on this disposable database
        // before upgrading a populated copy of the preceding schema.
        await migrator.MigrateAsync("AddExamSessions", Cancellation);
        Assert.Equal(5, await db.RefTests.CountAsync(Cancellation));
        await migrator.MigrateAsync("AddExamScheduling", Cancellation);
        await migrator.MigrateAsync("AddExamScheduling", Cancellation);
        var attempts = await db.RefTests.AsNoTracking().ToDictionaryAsync(t => t.Id, Cancellation);
        Assert.Equal(5, attempts.Count);
        Assert.All(attempts.Values, attempt =>
        {
            Assert.Null(attempt.Schedule);
            Assert.Null(attempt.StartBeforeUtc);
            Assert.Null(attempt.ScheduleRevision);
            Assert.Equal(Created, attempt.CreatedAt);
        });
        Assert.Null(attempts[immediate.Id].ScheduledAt);
        Assert.Equal(RefTestStatus.Pending, attempts[immediate.Id].Status);
        Assert.Equal(Opens, attempts[scheduled.Id].ScheduledAt);
        Assert.Equal(entry.Id, attempts[scheduled.Id].ExamSessionEntryId);
        Assert.Equal(RefTestStatus.Pending, attempts[scheduled.Id].Status);
        Assert.Equal(RefTestStatus.InProgress, attempts[running.Id].Status);
        Assert.Equal(Created, attempts[running.Id].StartedAt);
        Assert.Equal(RefTestStatus.Completed, attempts[completed.Id].Status);
        Assert.Equal(completed.Percentage, attempts[completed.Id].Percentage);
        Assert.Equal(["a"], attempts[completed.Id].SelectedAnswerIds);
        Assert.Equal(RefTestStatus.Expired, attempts[expired.Id].Status);
        Assert.Equal(expired.ExpiredAt, attempts[expired.Id].ExpiredAt);
        var legacy = await db.ExamSessions.SingleAsync(Cancellation);
        Assert.Null(legacy.Settings.Schedule);
        Assert.Equal(Opens, legacy.Settings.ScheduledAt);
        Assert.Equal(["q"], legacy.Settings.SharedQuestionIds);
    }

    [Fact]
    public async Task Stored_and_legacy_windows_agree_with_the_database_at_each_boundary()
    {
        await using var db = new RefTestManagementContext(ExamSessionPersistenceTests.MigrationOptions());
        if (db.Database.IsSqlite())
            await db.Database.OpenConnectionAsync(Cancellation);
        await db.Database.MigrateAsync(Cancellation);
        var title = RefTestTitle.Create("Start boundaries");
        var relative = Attempt(title.Id, schedule: Window);
        var earlier = new RefTestSchedule(InvitationMode.AtOpening, Opens, Opens, Opens.AddHours(1), "UTC");
        var fixedEnd = Attempt(title.Id, schedule: earlier);
        var scheduled = Attempt(title.Id, Opens);
        var immediate = Attempt(title.Id);
        var laterAnchor = Attempt(title.Id, Created.AddHours(-1));
        var running = Attempt(title.Id, schedule: Window);
        var start = Cutoff.AddSeconds(-1);
        running.AcceptPrivacyNotice("v1", start);
        running.Start("v1", start);
        running.ExtendTime(10);
        db.AddRange(title, relative, fixedEnd, scheduled, immediate, laterAnchor, running);
        await db.SaveChangesAsync(Cancellation);
        db.ChangeTracker.Clear();

        var attempts = await db.RefTests.AsNoTracking().ToDictionaryAsync(t => t.Id, Cancellation);
        Assert.Equal(Window, attempts[relative.Id].Schedule);
        Assert.Equal(earlier, attempts[fixedEnd.Id].Schedule);
        Assert.Equal(1L, attempts[relative.Id].ScheduleRevision);
        Assert.Equal(Opens, attempts[relative.Id].ScheduledAt);
        Assert.Equal(Cutoff, attempts[relative.Id].StartBeforeUtc);
        var runningDue = start.AddMinutes(40) + RefTestExpirationRules.DeadlineGrace;
        DateTime[] boundaries = [Created + Validity, Opens, earlier.StartBeforeUtc, Cutoff, runningDue];
        foreach (var boundary in boundaries)
        foreach (var seconds in new[] { -1, 0, 1 })
        {
            var now = boundary.AddSeconds(seconds);
            var dueIds = db.RefTests.Where(RefTestExpirationQueries.IsDueForExpiration(now, Validity))
                .Select(t => t.Id);
            var due = await dueIds.ToListAsync(Cancellation);
            var open = await db.RefTests.Where(t => t.Status == RefTestStatus.Pending && !t.IsAnonymized
                    && (t.ScheduledAt == null || t.ScheduledAt <= now) && !dueIds.Contains(t.Id))
                .Select(t => t.Id).ToListAsync(Cancellation);
            foreach (var attempt in attempts.Values)
            {
                Assert.Equal(attempt.IsExpired(Validity, now), due.Contains(attempt.Id));
                Assert.Equal(attempt.CanStartAt(now, Validity), open.Contains(attempt.Id));
            }

            Assert.Equal(now >= Created + Validity, due.Contains(immediate.Id));
            Assert.Equal(now >= Created + Validity, due.Contains(laterAnchor.Id));
            Assert.Equal(now >= Cutoff, due.Contains(scheduled.Id));
            Assert.Equal(now >= Cutoff, due.Contains(relative.Id));
            Assert.Equal(now >= earlier.StartBeforeUtc, due.Contains(fixedEnd.Id));
            Assert.Equal(now >= runningDue, due.Contains(running.Id));
            Assert.Equal(now >= Opens && now < Cutoff, attempts[relative.Id].CanStartAt(now, Validity));
            Assert.Equal(now >= Opens && now < Cutoff, attempts[scheduled.Id].CanStartAt(now, Validity));
            Assert.Equal(now >= Opens && now < earlier.StartBeforeUtc, attempts[fixedEnd.Id].CanStartAt(now, Validity));
        }

        // Changing the global interval must affect only legacy rows, not a confirmed snapshot.
        var shorter = TimeSpan.FromDays(1);
        var dueSooner = await db.RefTests.Where(RefTestExpirationQueries.IsDueForExpiration(Opens + shorter, shorter))
            .Select(t => t.Id).ToListAsync(Cancellation);
        Assert.Contains(scheduled.Id, dueSooner);
        Assert.DoesNotContain(relative.Id, dueSooner);
    }

    [Fact]
    public async Task Stale_attempt_prevents_a_partial_session_schedule_replacement()
    {
        var options = ExamSessionPersistenceTests.MigrationOptions();
        await using var db = new RefTestManagementContext(options);
        if (db.Database.IsSqlite())
            await db.Database.OpenConnectionAsync(Cancellation);
        await db.Database.MigrateAsync(Cancellation);
        var title = RefTestTitle.Create("Shared schedule");
        var settings = new ExamSessionSettings(1, 30, ExamQuestionSelection.SharedRandom, [], ["q"], true, false,
            Window.OpensAtUtc, schedule: Window);
        var session = ExamSession.Create(Guid.NewGuid(), "Sitting", title.Id, settings, Created);
        var attempt = Attempt(title.Id, schedule: Window);
        var entry = session.AddEntry(session.CreationRequestId, Guid.NewGuid(), 1, Created);
        entry.LinkAttempt(attempt, Created);
        var receipt = session.ConfirmSubmission(session.CreationRequestId, ExamSessionOperation.Create, [entry], Created);
        db.AddRange(title, session, entry, receipt, attempt);
        await db.SaveChangesAsync(Cancellation);
        db.ChangeTracker.Clear();

        var previous = await db.ExamSessions.SingleAsync(Cancellation);
        var stale = await db.RefTests.SingleAsync(Cancellation);
        await using var competitor = new RefTestManagementContext(options);
        if (db.Database.IsSqlite())
            competitor.Database.SetDbConnection(db.Database.GetDbConnection());
        var winner = await competitor.RefTests.SingleAsync(Cancellation);
        winner.SendInvitation(Created.AddHours(1));
        await competitor.SaveChangesAsync(Cancellation);

        var replacement = new RefTestSchedule(InvitationMode.Scheduled, Window.InvitationAtUtc, Opens,
            Cutoff.AddDays(1), Window.TimeZoneId);
        previous.ReplaceSchedule(replacement);
        stale.ReplaceSchedule(replacement);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => db.SaveChangesAsync(Cancellation));
        db.ChangeTracker.Clear();

        var unchanged = await db.ExamSessions.SingleAsync(Cancellation);
        var delivered = await db.RefTests.SingleAsync(Cancellation);
        Assert.Equal(Window, unchanged.Settings.Schedule);
        Assert.Equal(Window, delivered.Schedule);
        Assert.Equal(winner.InvitationSentAt, delivered.InvitationSentAt);
        unchanged.ReplaceSchedule(replacement);
        delivered.ReplaceSchedule(replacement);
        await db.SaveChangesAsync(Cancellation);
        db.ChangeTracker.Clear();

        var updated = await db.ExamSessions.SingleAsync(Cancellation);
        var rescheduled = await db.RefTests.SingleAsync(Cancellation);
        Assert.Equal(replacement, updated.Settings.Schedule);
        Assert.Equal(2L, updated.Settings.ScheduleRevision);
        Assert.Equal(["q"], updated.Settings.SharedQuestionIds);
        Assert.Equal(replacement, rescheduled.Schedule);
        Assert.Equal(2L, rescheduled.ScheduleRevision);
        Assert.Equal(winner.InvitationSentAt, rescheduled.InvitationSentAt);
    }

    private static RefTest Attempt(Guid title, DateTime? opening = null, RefTestSchedule? schedule = null) =>
        RefTest.Create(title, "Test", "Fixture", "fixture@example.invalid", 1, 30, ["q"], true, false,
            scheduledAt: opening, now: Created, schedule: schedule);
}
