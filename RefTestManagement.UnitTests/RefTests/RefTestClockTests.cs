using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>
/// The domain takes the current time from its caller, so time-dependent rules can be checked at
/// an exact instant instead of racing the system clock.
/// </summary>
public sealed class RefTestClockTests
{
    private static readonly DateTime T0 = new(2026, 1, 1, 12, 0, 0, DateTimeKind.Utc);

    private static RefTest NewRefTest(DateTime? scheduledAt = null) =>
        RefTest.Create(
            Guid.NewGuid(), "Ada", "Lovelace", "ada@example.org",
            numberOfQuestions: 2, maxTimeInMinutes: 30, questionIds: ["q1", "q2"],
            sendInvitationAutomatically: false, sendResultsAutomatically: false,
            scheduledAt: scheduledAt, now: T0);

    [Fact]
    public void Create_StampsTheSuppliedTime()
    {
        Assert.Equal(T0, NewRefTest().CreatedAt);
    }

    [Fact]
    public void Start_HonoursTheScheduleAtTheSuppliedTime()
    {
        var refTest = NewRefTest(scheduledAt: T0.AddHours(1));
        refTest.AcceptPrivacyNotice("v1", T0);

        Assert.Throws<RefTestValidationException>(() => refTest.Start("v1", T0.AddMinutes(59)));

        refTest.Start("v1", T0.AddHours(1));
        Assert.Equal(T0.AddHours(1), refTest.StartedAt);
    }

    [Fact]
    public void Stored_deadline_is_independent_of_approval_and_the_current_default()
    {
        var opening = T0.AddDays(10);
        var cutoff = opening.AddDays(7);
        var schedule = new RefTestSchedule(InvitationMode.Disabled, null, opening, cutoff, "UTC");
        RefTest PendingApproval() => RefTest.Create(Guid.NewGuid(), "Test", "Fixture", "test@example.invalid",
            1, 30, ["q"], false, false, requiresApproval: true, now: T0, schedule: schedule);

        var test = PendingApproval();
        Assert.False(test.CanStartAt(opening, TimeSpan.FromDays(1)));
        test.Approve(opening.AddDays(1));
        Assert.True(test.CanStartAt(cutoff.AddSeconds(-1), TimeSpan.FromDays(1)));
        Assert.False(test.CanStartAt(cutoff, TimeSpan.FromDays(30)));
        test.AcceptPrivacyNotice("v1", opening.AddDays(1));
        Assert.Throws<RefTestExpiredException>(() => test.Start("v1", cutoff));
        Assert.Null(test.StartedAt);
        Assert.Equal(RefTestStatus.Pending, test.Status);

        var late = PendingApproval();
        Assert.Throws<RefTestExpiredException>(() => late.Approve(cutoff));
        Assert.Equal(RefTestStatus.PendingApproval, late.Status);
        Assert.Equal(T0, late.CreatedAt);
    }

    [Fact]
    public void Window_is_half_open_and_does_not_limit_a_running_test_or_its_extension()
    {
        var test = NewRefTest();
        var opening = T0.AddDays(10);
        var cutoff = opening.AddDays(7);
        var schedule = new RefTestSchedule(InvitationMode.Disabled, null, opening, cutoff, "UTC");
        test.ReplaceSchedule(schedule);
        test.AcceptPrivacyNotice("v1", T0);
        var validity = TimeSpan.FromDays(7);
        Assert.False(test.CanStartAt(opening.AddSeconds(-1), validity));
        Assert.True(test.CanStartAt(opening, validity));
        Assert.True(test.CanStartAt(cutoff.AddSeconds(-1), validity));
        test.Start("v1", cutoff.AddSeconds(-1));
        test.ExtendTime(10);
        var due = test.StartedAt!.Value.AddMinutes(40) + RefTestExpirationRules.DeadlineGrace;
        Assert.False(test.IsExpired(validity, cutoff));
        Assert.False(test.IsExpired(validity, due.AddSeconds(-1)));
        Assert.True(test.IsExpired(validity, due));
        Assert.Throws<InvalidRefTestStatusException>(() => test.ReplaceSchedule(schedule));
    }

    [Fact]
    public void Timing_and_delivery_changes_only_advance_the_schedule_revision_once()
    {
        var test = NewRefTest();
        var schedule = new RefTestSchedule(InvitationMode.AtOpening, T0, T0, T0.AddHours(1), "UTC");
        test.ReplaceSchedule(schedule);
        test.ReplaceSchedule(schedule);
        test.UpdateNotificationSettings(sendResultsAutomatically: true);
        Assert.Equal(1L, test.ScheduleRevision);
        test.ReplaceSchedule(new RefTestSchedule(InvitationMode.AtOpening, T0, T0, T0.AddHours(1), "UTC", 3600));
        Assert.Equal(1L, test.ScheduleRevision);
        Assert.Equal(3600L, test.ScheduleValiditySeconds);
        test.UpdateNotificationSettings(sendInvitationsAutomatically: false);
        Assert.Equal(2L, test.ScheduleRevision);
        Assert.Equal(InvitationMode.Disabled, test.Schedule!.Mode);
        Assert.Null(test.InvitationAtUtc);
        test.UpdateNotificationSettings(sendInvitationsAutomatically: false);
        Assert.Equal(2L, test.ScheduleRevision);
        test.Anonymize(T0);
        Assert.Throws<InvalidRefTestStatusException>(() => test.ReplaceSchedule(schedule));
        Assert.False(test.CanStartAt(T0, TimeSpan.FromDays(7)));
        Assert.False(test.IsExpired(TimeSpan.FromDays(7), T0.AddDays(8)));
    }

    [Fact]
    public void Deadline_IsEvaluatedAtTheSuppliedTime()
    {
        var refTest = NewRefTest();
        refTest.AcceptPrivacyNotice("v1", T0);
        refTest.Start("v1", T0);
        var deadline = T0.AddMinutes(30).Add(RefTestExpirationRules.DeadlineGrace);

        Assert.False(refTest.HasPassedDeadline(deadline.AddTicks(-1)));
        Assert.True(refTest.HasPassedDeadline(deadline));
        Assert.Throws<InvalidRefTestStatusException>(() => refTest.SaveProgress(1, ["a1"], now: deadline));

        refTest.SaveProgress(1, ["a1"], now: deadline.AddTicks(-1));
        refTest.Complete(1, 1, 2, 50, ["a1"], [], [], now: deadline.AddTicks(-1));
        Assert.Equal(deadline.AddTicks(-1), refTest.CompletedAt);
    }

    [Fact]
    public void IsExpired_UsesTheSuppliedTime()
    {
        var refTest = NewRefTest();
        var expiry = TimeSpan.FromDays(7);

        Assert.False(refTest.IsExpired(expiry, T0.AddDays(7).AddTicks(-1)));
        Assert.True(refTest.IsExpired(expiry, T0.AddDays(7)));

        refTest.Expire(T0.AddDays(7));
        Assert.Equal(T0.AddDays(7), refTest.ExpiredAt);
    }

    [Fact]
    public async Task JobEnqueueService_StampsJobsWithItsTimeProvider()
    {
        var ct = TestContext.Current.CancellationToken;
        using var database = SqliteTestDatabase.Create();
        await using var context = database.CreateContext();
        var service = new JobEnqueueService(
            context,
            new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider()),
            NullLogger<JobEnqueueService>.Instance,
            new FixedTimeProvider(new DateTimeOffset(T0)));

        await service.EnqueueReportEmailAsync(
            new ReportEmailPayload(["staff@example.org"], [], "20260101"),
            cancellationToken: ct);

        var job = await context.Jobs.AsNoTracking().SingleAsync(ct);
        Assert.Equal(JobType.ReportEmail, job.JobType);
        Assert.Equal(T0, job.CreatedAt);
        Assert.Equal(T0, job.ExecuteAfter);
    }

    private sealed class FixedTimeProvider(DateTimeOffset utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => utcNow;
    }
}
