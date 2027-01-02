using Handball.Belgium.RefTestManagement.Application.ExamSessions;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionFixture;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ExamSessionScheduleTests
{
    private static readonly DateTimeOffset Now = new(2031, 2, 1, 8, 0, 0, TimeSpan.Zero);
    private static readonly RefTestScheduleRequest Later = new(InvitationMode.Disabled, "UTC",
        Now.AddDays(10), StartBefore: Now.AddDays(17));

    [Fact]
    public async Task Session_window_control_is_independent_of_attempt_rescheduling_and_bulk_actions()
    {
        using var fixture = new ExamSessionFixture { Now = Now };
        var created = await SeedAsync(fixture, 2);
        var command = SessionChange(created);
        var preview = await ReviewAsync(fixture, command);
        var confirmation = command with { PreviewFingerprint = preview.PreviewFingerprint };
        var blocked = await SubmitAsync(fixture, confirmation,
            FeatureSelection.Defaults.With(SettingId.FeatureMoveSessionWindow, false));
        Assert.Equal(FeatureAccess.Disabled, blocked.ErrorCode);
        Assert.False(blocked.Applied);
        var saved = await SubmitAsync(fixture, confirmation,
            FeatureSelection.Defaults.With(SettingId.FeatureMoveAttemptWindow, false)
                .With(SettingId.FeatureBulkActions, false));
        Assert.True(saved.Applied);
        Assert.Equal(2, saved.AffectedCount);
    }

    [Fact]
    public async Task A_failed_transport_reports_refresh_failure_and_still_attempts_each_topic_after_commit()
    {
        using var fixture = new ExamSessionFixture { Now = Now };
        var created = await SeedAsync(fixture, 2);
        var command = SessionChange(created);
        var review = await ReviewAsync(fixture, command);
        var sender = new RefTestSubscriptionsTests.FailingTopicEventSender();
        var subscriptions = new RefTestSubscriptionService(sender, NullLogger<RefTestSubscriptionService>.Instance);
        await using var db = fixture.CreateDbContext();
        var protection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        var jobs = new JobEnqueueService(db, protection, NullLogger<JobEnqueueService>.Instance, fixture);
        await using var work = new EfRefTestScheduleUnitOfWork(fixture, jobs, protection);
        var handler = new RescheduleRefTestsHandler(work, subscriptions, fixture, new RefTestExpirationConfiguration(),
            _ => Task.FromResult(true), FeatureSelection.Defaults);
        var confirm = command with { PreviewFingerprint = review.PreviewFingerprint };
        var saved = await handler.HandleAsync(confirm, Cancellation);
        Assert.True(saved.Applied);
        Assert.True(saved.RefreshFailed);
        Assert.Equal(5, sender.Calls);
        Assert.Equal("REFTEST_SCHEDULE_CONFLICT", (await handler.HandleAsync(confirm, Cancellation)).ErrorCode);
        Assert.Equal(5, sender.Calls);
        Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.Type == "ExamSessionScheduleChanged", Cancellation));
    }

    [Fact]
    public async Task Delivery_beyond_the_first_roster_page_invalidates_review_and_the_fresh_edit_preserves_the_draw()
    {
        using var fixture = new ExamSessionFixture { Now = Now };
        var created = await SeedAsync(fixture, 102);
        Assert.Equal(102, created.Accepted);
        var change = SessionChange(created);
        var preview = await ReviewAsync(fixture, change);
        Assert.Equal(102, preview.AffectedCount);
        Assert.Equal(0, preview.DeliveredCount);

        // A delivery does not increment the sitting's version. The review must cover the last row too.
        await using var db = fixture.CreateDbContext();
        var lastId = created.Rows[^1].EntryId;
        var last = await db.RefTests.SingleAsync(t => t.ExamSessionEntryId == lastId, Cancellation);
        var questions = last.QuestionIds.ToArray();
        var originalWindow = last.Schedule;
        last.SendInvitation(Now.UtcDateTime);
        await db.SaveChangesAsync(Cancellation);
        var stale = await SubmitAsync(fixture, change with { PreviewFingerprint = preview.PreviewFingerprint });
        Assert.Equal("REFTEST_SCHEDULE_CONFLICT", stale.ErrorCode);
        Assert.False(stale.Applied);
        var unchanged = await db.ExamSessions.AsNoTracking().SingleAsync(Cancellation);
        Assert.Equal(created.CommittedVersion, unchanged.Version);
        Assert.Equal(originalWindow, unchanged.Settings.Schedule);

        var fresh = await ReviewAsync(fixture, change);
        Assert.Equal(1, fresh.DeliveredCount);
        Assert.Equal(102, fresh.AffectedCount);
        Assert.Equal(0, fresh.ExcludedCount);
        var applied = await SubmitAsync(fixture, change with { PreviewFingerprint = fresh.PreviewFingerprint });
        Assert.True(applied.Applied);
        Assert.Equal(1, applied.DeliveredCount);
        var session = await db.ExamSessions.AsNoTracking().SingleAsync(Cancellation);
        Assert.Equal(created.CommittedVersion + 1, session.Version);
        Assert.Equal(2L, session.Settings.ScheduleRevision);
        Assert.Equal(fresh.Proposed, session.Settings.Schedule);
        Assert.Equal(questions, session.Settings.SharedQuestionIds.ToArray());
        var attempts = await db.RefTests.AsNoTracking().ToListAsync(Cancellation);
        Assert.Equal(102, attempts.Count);
        Assert.All(attempts, attempt =>
        {
            Assert.Equal(fresh.Proposed, attempt.Schedule);
            Assert.Equal(questions, attempt.QuestionIds.ToArray());
        });
        var delivered = Assert.Single(attempts, t => t.ExamSessionEntryId == lastId);
        Assert.Equal(Now.UtcDateTime, delivered.InvitationSentAt);
        Assert.True(last.Token == delivered.Token);
        Assert.Equal(1, fixture.Draws);
        Assert.False(await db.Jobs.AnyAsync(Cancellation));
    }

    [Fact]
    public async Task Uncreated_entries_keep_their_retry_deadline_and_inherit_the_revised_window_on_recovery()
    {
        using var fixture = new ExamSessionFixture { Now = Now, FailDraw = 2 };
        var created = await SeedAsync(fixture, 3, ExamQuestionSelection.RandomPerParticipant);
        Assert.Equal(2, created.Accepted);
        var failedId = created.Rows[1].EntryId;
        await using var db = fixture.CreateDbContext();
        var failed = await db.ExamSessionEntries.AsNoTracking().SingleAsync(e => e.Id == failedId, Cancellation);
        fixture.Now = Now.AddDays(1);
        var change = SessionChange(created);
        var review = await ReviewAsync(fixture, change);
        Assert.Equal(2, review.AffectedCount);
        Assert.Equal(1, review.ExcludedCount);
        var saved = await SubmitAsync(fixture, change with { PreviewFingerprint = review.PreviewFingerprint });
        Assert.True(saved.Applied);
        var remaining = await db.ExamSessionEntries.AsNoTracking().SingleAsync(e => e.Id == failedId, Cancellation);
        Assert.Equal(failed.RetryExpiresAtUtc, remaining.RetryExpiresAtUtc);
        Assert.Equal(failed.Version, remaining.Version);
        Assert.Equal(failed.Failure, remaining.Failure);

        fixture.FailDraw = 0;
        var recovered = await fixture.Handler().HandleAsync(Retry(created, 1), Cancellation);
        Assert.Equal(1, recovered.Accepted);
        var attempts = await db.RefTests.AsNoTracking().ToListAsync(Cancellation);
        Assert.Equal(3, attempts.Count);
        Assert.All(attempts, attempt => Assert.Equal(review.Proposed, attempt.Schedule));
        var publication = RefTestPublicationDefaults.Freeze(true, Now.UtcDateTime);
        Assert.Equal(publication, (await db.ExamSessions.AsNoTracking().SingleAsync(Cancellation)).Settings.PublicationPolicy);
        Assert.All(attempts, attempt => Assert.Equal(publication, attempt.PublicationPolicy));
        Assert.Contains(attempts, attempt => attempt.ExamSessionEntryId == failedId);
        Assert.False(await db.Jobs.AnyAsync(Cancellation));
    }

    [Fact]
    public async Task Only_a_locked_sitting_allows_an_individual_override_and_only_before_that_attempt_starts()
    {
        using var fixture = new ExamSessionFixture { Now = Now };
        var created = await SeedAsync(fixture, 3);
        await using var db = fixture.CreateDbContext();
        var attempts = await db.RefTests.ToListAsync(Cancellation);
        var running = attempts[0];
        var selected = attempts[1];
        var sibling = attempts[2];
        var individual = new RescheduleRefTestsCommand(selected.Id, selected.Version, Later, null, false);
        Assert.Equal("REFTEST_SCHEDULE_CLOSED", (await SubmitAsync(fixture, individual)).ErrorCode);

        running.RegenerateToken();
        await db.SaveChangesAsync(Cancellation);
        await PrivacyNoticeTestData.ConfirmAsync(db, running, Now.UtcDateTime);
        await using (var start = fixture.CreateDbContext())
            await SessionStartFixture.StartAsync(start, running.GetIssuedToken(), fixture);
        var locked = await db.ExamSessions.AsNoTracking().SingleAsync(Cancellation);
        var defaults = SessionChange(created) with { ExpectedVersion = locked.Version };
        Assert.Equal("REFTEST_SCHEDULE_CLOSED", (await SubmitAsync(fixture, defaults)).ErrorCode);
        var current = await db.RefTests.AsNoTracking().SingleAsync(t => t.Id == running.Id, Cancellation);
        var started = individual with { Id = running.Id, ExpectedVersion = current.Version };
        Assert.Equal("REFTEST_SCHEDULE_CLOSED", (await SubmitAsync(fixture, started)).ErrorCode);

        var preview = await ReviewAsync(fixture, individual);
        Assert.True(preview.IsOverride);
        Assert.Equal(1, preview.AffectedCount);
        var saved = await SubmitAsync(fixture, individual with { PreviewFingerprint = preview.PreviewFingerprint });
        Assert.True(saved.Applied);
        Assert.True(saved.IsOverride);
        var after = await db.ExamSessions.AsNoTracking().SingleAsync(Cancellation);
        // The individual window participates in the close guard without changing the frozen defaults.
        Assert.Equal(locked.Version + 1, after.Version);
        Assert.Equal(locked.PublicationRevision + 1, after.PublicationRevision);
        Assert.Equal(locked.Settings.ScheduleRevision, after.Settings.ScheduleRevision);
        Assert.Equal(locked.Settings.Schedule, after.Settings.Schedule);
        Assert.Equal(Now.UtcDateTime, after.RosterLockedAtUtc);
        var rows = await db.RefTests.AsNoTracking().ToDictionaryAsync(t => t.Id, Cancellation);
        Assert.Equal(preview.Proposed, rows[selected.Id].Schedule);
        Assert.Equal(sibling.Schedule, rows[sibling.Id].Schedule);
        Assert.Equal(sibling.Version, rows[sibling.Id].Version);
        Assert.Equal(current.Version, rows[running.Id].Version);
        Assert.Equal(current.StartedAt, rows[running.Id].StartedAt);
    }

    [Fact]
    public async Task An_unchanged_review_cannot_authorize_another_proposal_and_does_not_write_on_confirmation()
    {
        using var fixture = new ExamSessionFixture { Now = Now };
        var created = await SeedAsync(fixture, 2);
        var original = SessionChange(created) with
        {
            Schedule = new RefTestScheduleRequest(InvitationMode.Disabled, "UTC", Now, Validity: TimeSpan.FromDays(7))
        };
        await using var db = fixture.CreateDbContext();
        var auditCount = await db.AuditEvents.CountAsync(Cancellation);
        var preview = await ReviewAsync(fixture, original);
        Assert.Equal(0, preview.AffectedCount);
        var confirmed = original with { PreviewFingerprint = preview.PreviewFingerprint };
        var altered = await SubmitAsync(fixture, confirmed with { Schedule = Later });
        Assert.Equal("REFTEST_SCHEDULE_CONFLICT", altered.ErrorCode);
        var unchanged = await SubmitAsync(fixture, confirmed);
        Assert.Null(unchanged.ErrorCode);
        Assert.False(unchanged.Applied);
        Assert.Equal(auditCount, await db.AuditEvents.CountAsync(Cancellation));
        Assert.Equal(created.CommittedVersion, (await db.ExamSessions.SingleAsync(Cancellation)).Version);
        Assert.All(await db.RefTests.ToListAsync(Cancellation), t => Assert.Equal(1L, t.Version));
    }

    private static Task<ExamSessionCreationOutcome> SeedAsync(ExamSessionFixture fixture, int count,
        ExamQuestionSelection selection = ExamQuestionSelection.SharedRandom)
    {
        var create = Create(count, selection);
        return fixture.Handler().HandleAsync(create with
        {
            Setup = create.Setup with { SendAutomatedInvitations = false }
        }, Cancellation);
    }

    private static RescheduleRefTestsCommand SessionChange(ExamSessionCreationOutcome created) =>
        new(created.SessionId, created.CommittedVersion, Later, null, true);

    private static async Task<ScheduleChangeResult> ReviewAsync(ExamSessionFixture fixture, RescheduleRefTestsCommand command)
    {
        var preview = await SubmitAsync(fixture, command);
        Assert.Null(preview.ErrorCode);
        Assert.False(preview.Applied);
        Assert.NotNull(preview.PreviewFingerprint);
        Assert.NotNull(preview.Proposed);
        return preview;
    }

    private static async Task<ScheduleChangeResult> SubmitAsync(ExamSessionFixture fixture, RescheduleRefTestsCommand command,
        FeatureSelection? features = null)
    {
        await using var db = fixture.CreateDbContext();
        var protection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        var jobs = new JobEnqueueService(db, protection, NullLogger<JobEnqueueService>.Instance, fixture);
        await using var work = new EfRefTestScheduleUnitOfWork(fixture, jobs, protection);
        return await new RescheduleRefTestsHandler(work, SessionStartFixture.Subscriptions(), fixture,
            new RefTestExpirationConfiguration(), _ => Task.FromResult(true), features ?? FeatureSelection.Defaults)
            .HandleAsync(command, Cancellation);
    }
}
