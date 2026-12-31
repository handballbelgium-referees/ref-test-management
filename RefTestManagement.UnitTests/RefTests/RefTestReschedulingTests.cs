using System.Reflection;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionFixture;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class RefTestReschedulingTests : IDisposable
{
    private static readonly DateTimeOffset Now = new(2031, 2, 1, 8, 0, 0, TimeSpan.Zero);
    private readonly ExamSessionFixture _fixture = new() { Now = Now };
    private readonly RefTestInvitationTokenProtection _protection = new(new EphemeralDataProtectionProvider());
    private readonly List<Guid> _published = [];
    private bool _failRefresh;

    private JobEnqueueService Jobs(RefTestManagementContext db) =>
        new(db, _protection, NullLogger<JobEnqueueService>.Instance, _fixture);

    private async Task<RefTest> SeedAsync(InvitationIntent? queued = InvitationIntent.Automatic,
        bool delivered = false, bool approval = false)
    {
        await using var db = _fixture.CreateDbContext();
        var title = RefTestTitle.Create("Schedule");
        var mode = queued == InvitationIntent.Manual ? InvitationMode.Disabled : InvitationMode.AsSoonAsEligible;
        var schedule = new RefTestSchedule(mode, null, Now.UtcDateTime, Now.AddDays(7).UtcDateTime, "UTC");
        var attempt = RefTest.Create(title.Id, Participant.FirstName, Participant.LastName, Participant.Email,
            1, 30, ["q"], mode != InvitationMode.Disabled, false, requiresApproval: approval,
            now: Now.UtcDateTime, schedule: schedule);
        db.AddRange(title, attempt);
        if (delivered)
            attempt.SendInvitation(Now.UtcDateTime);
        if (queued.HasValue)
            await Jobs(db).EnqueueInvitationEmailAsync(attempt, saveChanges: false,
                intent: queued.Value, cancellationToken: Cancellation);
        await db.SaveChangesAsync(Cancellation);
        return attempt;
    }

    private static RescheduleRefTestsCommand Edit(RefTest attempt, InvitationMode mode = InvitationMode.AtOpening) =>
        new(attempt.Id, attempt.Version, new RefTestScheduleRequest(mode, "UTC", Now.AddDays(10),
            Validity: TimeSpan.FromDays(7)), null, false);

    private async Task<ScheduleChangeResult> SubmitAsync(RescheduleRefTestsCommand command, Func<bool>? allowed = null,
        FeatureSelection? features = null)
    {
        await using var db = _fixture.CreateDbContext();
        await using var unit = new EfRefTestScheduleUnitOfWork(_fixture, Jobs(db), _protection);
        var events = DispatchProxy.Create<IRefTestSubscriptionService, ServiceProxy>();
        ((ServiceProxy)(object)events).Call = (method, args) =>
        {
            Assert.Equal(nameof(IRefTestSubscriptionService.PublishRefTestRescheduledAsync), method);
            _published.Add((Guid)args[0]!);
            return _failRefresh ? Task.FromException(new InvalidOperationException("Refresh failed.")) : Task.CompletedTask;
        };
        var handler = new RescheduleRefTestsHandler(unit, events, _fixture, new RefTestExpirationConfiguration(),
            _ => Task.FromResult(allowed?.Invoke() ?? true), features ?? FeatureSelection.Defaults);
        return await handler.HandleAsync(command, Cancellation);
    }

    private async Task<RescheduleRefTestsCommand> ReviewAsync(RescheduleRefTestsCommand command)
    {
        var preview = await SubmitAsync(command);
        Assert.Null(preview.ErrorCode);
        Assert.False(preview.Applied);
        Assert.NotNull(preview.PreviewFingerprint);
        return command with { PreviewFingerprint = preview.PreviewFingerprint };
    }

    [Theory]
    [InlineData(SettingId.FeatureMoveAttemptWindow)]
    [InlineData(SettingId.FeatureNewAutoInvitations)]
    [InlineData(SettingId.FeatureChangeNotifications)]
    public async Task Disabled_change_rejects_a_reviewed_enrollment_without_touching_the_manual_request(SettingId id)
    {
        var attempt = await SeedAsync(InvitationIntent.Manual);
        var command = await ReviewAsync(Edit(attempt));
        var blocked = await SubmitAsync(command, features: FeatureSelection.Defaults.With(id, false));
        Assert.Equal(FeatureAccess.Disabled, blocked.ErrorCode);
        Assert.False(blocked.Applied);
        Assert.Empty(_published);
        await using var db = _fixture.CreateDbContext();
        Assert.Equal(attempt.Schedule, (await db.RefTests.SingleAsync(Cancellation)).Schedule);
        Assert.Equal(JobStatus.Pending, (await db.Jobs.SingleAsync(Cancellation)).Status);
    }

    [Fact]
    public async Task A_new_mail_restriction_does_not_cancel_authorized_retiming()
    {
        var attempt = await SeedAsync();
        var command = await ReviewAsync(Edit(attempt));
        var held = FeatureSelection.Defaults.With(SettingId.FeatureNewAutoInvitations, false)
            .With(SettingId.FeatureRequestInvitations, false).With(SettingId.FeatureDispatchInvitations, false);
        var saved = await SubmitAsync(command, features: held);
        Assert.True(saved.Applied);
        await using var db = _fixture.CreateDbContext();
        Assert.Equal(attempt.Token, (await db.RefTests.SingleAsync(Cancellation)).Token);
        Assert.Equal(1, await db.Jobs.CountAsync(j => j.Status == JobStatus.Pending, Cancellation));
    }

    [Theory]
    [InlineData(InvitationIntent.Automatic, InvitationMode.AtOpening, true)]
    [InlineData(InvitationIntent.Automatic, InvitationMode.Disabled, false)]
    [InlineData(InvitationIntent.Manual, InvitationMode.Disabled, true)]
    [InlineData(InvitationIntent.Manual, InvitationMode.AtOpening, true)]
    public async Task Supersedes_only_the_target_invitation_and_preserves_delivery_intent(
        InvitationIntent intent, InvitationMode mode, bool replaced)
    {
        var attempt = await SeedAsync(intent);
        await using var db = _fixture.CreateDbContext();
        var original = await db.Jobs.AsNoTracking().SingleAsync(Cancellation);
        var other = Job.Create(JobType.InvitationEmail, "{}", refTestId: Guid.NewGuid());
        var expiration = Job.Create(JobType.RefTestExpiration, "{}", refTestId: attempt.Id);
        var resultMail = Job.Create(JobType.ResultEmail, "{}", refTestId: attempt.Id);
        db.AddRange(other, expiration, resultMail);
        await db.SaveChangesAsync(Cancellation);

        var command = await ReviewAsync(Edit(attempt, mode));
        Assert.Empty(_published);
        Assert.Equal(4, await db.Jobs.CountAsync(j => j.Status == JobStatus.Pending, Cancellation));
        _failRefresh = true;
        var result = await SubmitAsync(command);
        Assert.True(result.Applied);
        Assert.True(result.RefreshFailed);
        Assert.Equal(attempt.Id, Assert.Single(_published));
        Assert.Equal("REFTEST_SCHEDULE_CONFLICT", (await SubmitAsync(command)).ErrorCode);
        Assert.Single(_published);

        var saved = await db.RefTests.AsNoTracking().SingleAsync(Cancellation);
        Assert.Equal(2, saved.ScheduleRevision);
        Assert.Equal(Now.AddDays(10).UtcDateTime, saved.ScheduledAt);
        Assert.Equal(Now.AddDays(17).UtcDateTime, saved.StartBeforeUtc);
        Assert.True(saved.Token == attempt.Token && saved.ProtectedInvitationToken == attempt.ProtectedInvitationToken);
        var jobs = await db.Jobs.AsNoTracking().ToListAsync(Cancellation);
        Assert.Equal(JobStatus.Cancelled, jobs.Single(j => j.Id == original.Id).Status);
        foreach (var existing in new[] { other, expiration, resultMail })
            Assert.Equal(JobStatus.Pending, jobs.Single(j => j.Id == existing.Id).Status);
        Assert.Equal(replaced ? 5 : 4, jobs.Count);
        if (replaced)
        {
            var next = jobs.Single(j => j.RefTestId == attempt.Id && j.JobType == JobType.InvitationEmail &&
                                       j.Status == JobStatus.Pending);
            var payload = JsonSerializer.Deserialize<InvitationEmailPayload>(next.Payload, JsonSerializerOptions.Web)!;
            Assert.Equal(mode == InvitationMode.AtOpening ? saved.ScheduledAt : Now.UtcDateTime, next.ExecuteAfter);
            Assert.Equal(intent, payload.Intent);
            Assert.Equal(saved.ScheduleRevision, payload.ScheduleRevision);
            Assert.True(saved.Token == payload.TokenHash);
        }
    }

    [Fact]
    public async Task A_delivered_link_keeps_its_credential_and_requires_a_warning_without_resending()
    {
        var attempt = await SeedAsync(null, delivered: true);
        var command = Edit(attempt);
        var review = await SubmitAsync(command);
        Assert.Equal(1, review.DeliveredCount);
        Assert.True((await SubmitAsync(command with { PreviewFingerprint = review.PreviewFingerprint })).Applied);
        await using var read = _fixture.CreateDbContext();
        var saved = await read.RefTests.SingleAsync(Cancellation);
        Assert.True(RefTest.HashToken(attempt.GetIssuedToken()) == saved.Token);
        Assert.Equal(attempt.InvitationSentAt, saved.InvitationSentAt);
        Assert.Empty(await read.Jobs.ToListAsync(Cancellation));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Busy_or_unrecoverable_delivery_cannot_leave_cancelled_jobs_or_a_partial_edit(bool processing)
    {
        var attempt = await SeedAsync();
        await using var db = _fixture.CreateDbContext();
        var job = await db.Jobs.SingleAsync(Cancellation);
        var test = await db.RefTests.SingleAsync(Cancellation);
        if (processing)
            job.MarkAsProcessing(TimeSpan.FromMinutes(5), Now.UtcDateTime);
        else
            test.StoreProtectedInvitationToken(_protection.Protect(RefTest.Create(test.TitleId,
                Participant.FirstName, Participant.LastName, Participant.Email, 1, 30, ["q"], false, false).GetIssuedToken()));
        await db.SaveChangesAsync(Cancellation);

        var error = await SubmitAsync(Edit(test));
        Assert.Equal(processing ? "REFTEST_SCHEDULE_BUSY" : "REFTEST_SCHEDULE_REPAIR_REQUIRED", error.ErrorCode);
        Assert.Equal(attempt.Schedule, (await db.RefTests.AsNoTracking().SingleAsync(Cancellation)).Schedule);
        Assert.Equal(job.Status, (await db.Jobs.AsNoTracking().SingleAsync(Cancellation)).Status);
        Assert.False(await db.AuditEvents.AnyAsync(e => e.Type == "RefTestScheduleChanged", Cancellation));
        Assert.Empty(_published);
    }

    [Fact]
    public async Task Rescheduling_an_overdue_request_requires_a_fresh_approval_and_never_approves_or_invites_it()
    {
        var attempt = await SeedAsync(null, approval: true);
        _fixture.Now = Now.AddDays(7);

        async Task<ApproveRefTestsOutcome> ApproveAsync()
        {
            await using var db = _fixture.CreateDbContext();
            return await new ApproveRefTestsHandler(SessionStartFixture.Subscriptions(), _fixture)
                .HandleAsync([attempt.Id], "Approver", new EfRefTestUnitOfWork(db, Jobs(db)), Cancellation);
        }

        Assert.IsType<RefTestExpiredException>(Assert.Single((await ApproveAsync()).Failures).Exception);
        var command = await ReviewAsync(Edit(attempt));
        Assert.True((await SubmitAsync(command)).Applied);
        await using var read = _fixture.CreateDbContext();
        var pending = await read.RefTests.AsNoTracking().SingleAsync(Cancellation);
        Assert.Equal(RefTestStatus.PendingApproval, pending.Status);
        Assert.True(pending.Token == attempt.Token);
        Assert.False(await read.Jobs.AnyAsync(Cancellation));
        var approved = Assert.Single((await ApproveAsync()).Approved);
        Assert.Equal(RefTestStatus.Pending, approved.Status);
        Assert.Equal(pending.StartBeforeUtc, approved.StartBeforeUtc);
        var invitation = await read.Jobs.SingleAsync(j => j.JobType == JobType.InvitationEmail, Cancellation);
        Assert.Equal(Now.AddDays(10).UtcDateTime, invitation.ExecuteAfter);
    }

    [Fact]
    public async Task Failed_save_rolls_back_the_original_job_audit_and_schedule()
    {
        var attempt = await SeedAsync();
        var command = await ReviewAsync(Edit(attempt));
        _fixture.BeforeSave = () => throw new DbUpdateException("Injected write failure.");
        var failure = await SubmitAsync(command);
        Assert.False(failure.Applied);
        Assert.NotNull(failure.ErrorCode);
        await using var read = _fixture.CreateDbContext();
        Assert.Equal(attempt.Schedule, (await read.RefTests.SingleAsync(Cancellation)).Schedule);
        Assert.Equal(JobStatus.Pending, (await read.Jobs.SingleAsync(Cancellation)).Status);
        Assert.Empty(_published);
        Assert.False(await read.AuditEvents.AnyAsync(e => e.Type == "RefTestScheduleChanged", Cancellation));
        Assert.True((await SubmitAsync(command)).Applied);
    }

    [Fact]
    public async Task Permission_is_checked_again_after_review_and_before_committing()
    {
        var attempt = await SeedAsync();
        var command = await ReviewAsync(Edit(attempt));
        var checks = 0;
        var denied = await SubmitAsync(command, () => ++checks == 1);
        Assert.Equal("REFTEST_SCHEDULE_FORBIDDEN", denied.ErrorCode);
        Assert.Null(denied.Previous);
        Assert.Null(denied.Proposed);
        Assert.Equal(0, denied.AffectedCount);
        Assert.Empty(_published);
        await using var read = _fixture.CreateDbContext();
        Assert.Equal(attempt.Version, (await read.RefTests.SingleAsync(Cancellation)).Version);
        Assert.Equal(JobStatus.Pending, (await read.Jobs.SingleAsync(Cancellation)).Status);
    }

    [Fact]
    public async Task Review_and_write_share_validation_and_immediate_opening_uses_confirmation_time()
    {
        var attempt = await SeedAsync();
        var command = Edit(attempt);
        _fixture.Now = Now.AddHours(1);
        var invalid = new RefTestScheduleRequest(InvitationMode.Disabled, "UTC", Now.AddMinutes(30),
            StartBefore: Now.AddDays(1));
        Assert.Equal("REFTEST_SCHEDULE_INVALID", (await SubmitAsync(command with { Schedule = invalid })).ErrorCode);
        var incomplete = invalid with { OpensAt = null, StartBefore = null };
        Assert.Equal("REFTEST_SCHEDULE_INVALID", (await SubmitAsync(command with { Schedule = incomplete })).ErrorCode);
        var keepOpening = invalid with { OpensAt = Now };
        Assert.Null((await SubmitAsync(command with { Schedule = keepOpening })).ErrorCode);

        var immediate = incomplete with { Validity = TimeSpan.FromDays(2) };
        var confirm = await ReviewAsync(command with { Schedule = immediate });
        _fixture.Now = _fixture.Now.AddMinutes(15);
        var changed = await SubmitAsync(confirm);
        Assert.True(changed.Applied);
        Assert.Equal(_fixture.Now.UtcDateTime, changed.Proposed!.OpensAtUtc);
        Assert.Equal(_fixture.Now.AddDays(2).UtcDateTime, changed.Proposed.StartBeforeUtc);
    }

    [Fact]
    public async Task An_automatic_invitation_cannot_be_reenabled_without_an_authorized_pending_send()
    {
        var attempt = await SeedAsync();
        var disable = await ReviewAsync(Edit(attempt, InvitationMode.Disabled));
        Assert.True((await SubmitAsync(disable)).Applied);
        await using var db = _fixture.CreateDbContext();
        var current = await db.RefTests.SingleAsync(Cancellation);
        var enabled = await SubmitAsync(Edit(current));
        Assert.Equal("REFTEST_SCHEDULE_REPAIR_REQUIRED", enabled.ErrorCode);
        Assert.False((await db.RefTests.AsNoTracking().SingleAsync(Cancellation)).SendInvitationsAutomatically);
        Assert.Equal(JobStatus.Cancelled, (await db.Jobs.SingleAsync(Cancellation)).Status);
    }

    [Fact]
    public async Task A_manual_delay_must_still_be_deliverable_inside_the_new_window()
    {
        var attempt = await SeedAsync(InvitationIntent.Manual);
        await using var db = _fixture.CreateDbContext();
        var job = await db.Jobs.SingleAsync(Cancellation);
        job.DeferUntil(Now.AddDays(17).UtcDateTime);
        await db.SaveChangesAsync(Cancellation);
        var result = await SubmitAsync(Edit(attempt, InvitationMode.Disabled));
        Assert.Equal("REFTEST_SCHEDULE_INVALID", result.ErrorCode);
        Assert.Equal(JobStatus.Pending, (await db.Jobs.AsNoTracking().SingleAsync(Cancellation)).Status);
        Assert.Empty(_published);
    }

    [Fact]
    public async Task Approval_latency_cannot_backdate_a_new_opening()
    {
        var attempt = await SeedAsync();
        var command = await ReviewAsync(Edit(attempt));
        var checks = 0;
        var result = await SubmitAsync(command, () =>
        {
            if (++checks == 2)
                _fixture.Now = command.Schedule.OpensAt!.Value.AddSeconds(1);
            return true;
        });
        Assert.Equal("REFTEST_SCHEDULE_INVALID", result.ErrorCode);
        Assert.Empty(_published);
    }

    [Fact]
    public async Task Only_the_exact_fractional_legacy_opening_can_be_retained_and_the_audit_preserves_it()
    {
        var original = Now.AddDays(-1).AddMilliseconds(350);
        var title = RefTestTitle.Create("Legacy");
        var attempt = RefTest.Create(title.Id, Participant.FirstName, Participant.LastName, Participant.Email,
            1, 30, ["q"], false, false, now: original.UtcDateTime);
        await using var db = _fixture.CreateDbContext();
        db.AddRange(title, attempt);
        await db.SaveChangesAsync(Cancellation);
        var request = new RefTestScheduleRequest(InvitationMode.Disabled, "UTC", original,
            StartBefore: Now.AddDays(4));
        var edit = Edit(attempt) with { Schedule = request };
        var backdated = edit with { Schedule = request with { OpensAt = original.AddMilliseconds(1) } };
        Assert.Equal("REFTEST_SCHEDULE_INVALID", (await SubmitAsync(backdated)).ErrorCode);
        var preview = await SubmitAsync(edit);
        Assert.Equal(original.UtcDateTime, preview.LegacyPrevious!.OpensAtUtc);
        Assert.Equal(Now.AddDays(-1).AddSeconds(1).UtcDateTime, preview.Proposed!.OpensAtUtc);
        Assert.True((await SubmitAsync(edit with { PreviewFingerprint = preview.PreviewFingerprint })).Applied);
        var audit = await db.AuditEvents.SingleAsync(e => e.Type == "RefTestScheduleChanged", Cancellation);
        using var json = JsonDocument.Parse(audit.Data!);
        Assert.Equal(original.UtcDateTime, json.RootElement.GetProperty("old").GetProperty("opensAtUtc").GetDateTime());
    }

    public void Dispose() => _fixture.Dispose();
}
