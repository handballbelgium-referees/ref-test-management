using System.Reflection;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Lifecycle;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.ExamSessions;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Privacy;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionFixture;
using static Handball.Belgium.RefTestManagement.UnitTests.SessionStartFixture;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ExamSessionConcurrencyTests
{
    private static ExamSessionFixture ScheduleFixture() =>
        new() { Now = new DateTimeOffset(2031, 2, 1, 8, 0, 0, TimeSpan.Zero) };

    private static Task<ExamSessionCreationOutcome> CreateWithoutMailAsync(ExamSessionFixture fixture)
    {
        var command = Create(2, ExamQuestionSelection.RandomPerParticipant);
        return fixture.Handler().HandleAsync(command with
        {
            Setup = command.Setup with { SendAutomatedInvitations = false }
        }, Cancellation);
    }

    [Fact]
    public async Task First_start_blocks_a_reviewed_session_edit_including_its_unstarted_sibling()
    {
        using var fixture = ScheduleFixture();
        await CreateWithoutMailAsync(fixture);
        await using var seed = fixture.CreateDbContext();
        var attempt = await seed.RefTests.FirstAsync(Cancellation);
        attempt.RegenerateToken();
        await seed.SaveChangesAsync(Cancellation);
        await PrivacyNoticeTestData.ConfirmAsync(seed, attempt, fixture.Now.UtcDateTime);

        await AssertLostScheduleEditAsync(fixture, async () =>
        {
            await using var winner = fixture.CreateDbContext();
            await StartAsync(winner, attempt.GetIssuedToken(), fixture);
        });

        await using var read = fixture.CreateDbContext();
        Assert.Equal(fixture.Now.UtcDateTime, (await read.ExamSessions.SingleAsync(Cancellation)).RosterLockedAtUtc);
        Assert.Equal(1, await read.RefTests.CountAsync(t => t.Status == RefTestStatus.InProgress, Cancellation));
        Assert.Equal(1, await read.RefTests.CountAsync(t => t.Status == RefTestStatus.Pending, Cancellation));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Winning_roster_submission_keeps_the_original_schedule_for_every_attempt(bool retry)
    {
        using var fixture = ScheduleFixture();
        if (retry)
            fixture.FailDraw = 2;
        var created = await CreateWithoutMailAsync(fixture);
        Assert.Equal(retry ? 1 : 2, created.Accepted);

        await AssertLostScheduleEditAsync(fixture, async () =>
        {
            var submitted = retry
                ? await fixture.Handler().HandleAsync(Retry(created, 1), Cancellation)
                : await fixture.Handler().HandleAsync(new AddExamSessionEntriesCommand(
                    created.SessionId, Guid.NewGuid(), created.CommittedVersion, [Row()]), Cancellation);
            Assert.Equal(1, submitted.Accepted);
        });

        await using var read = fixture.CreateDbContext();
        Assert.Equal(retry ? 2 : 3, await read.RefTests.CountAsync(Cancellation));
        Assert.Equal(2, await read.ExamSessionSubmissions.CountAsync(Cancellation));
        Assert.False(await read.ExamSessionEntries.AnyAsync(e => e.Failure != null, Cancellation));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task A_winning_approval_or_withdrawal_invalidates_the_entire_review(bool approve)
    {
        using var fixture = ScheduleFixture();
        fixture.RequiresApproval = approve;
        await CreateWithoutMailAsync(fixture);
        await AssertLostScheduleEditAsync(fixture, async () =>
        {
            await using var winner = fixture.CreateDbContext();
            var attempt = await winner.RefTests.FirstAsync(Cancellation);
            if (approve)
                attempt.Approve(fixture.Now.UtcDateTime);
            else
            {
                var entry = await winner.ExamSessionEntries.SingleAsync(e => e.Id == attempt.ExamSessionEntryId, Cancellation);
                entry.Exclude(ExamEntryDisposition.Withdrawn, fixture.Now.UtcDateTime);
                attempt.Anonymize(fixture.Now.UtcDateTime);
            }
            await winner.SaveChangesAsync(Cancellation);
        });

        await using var read = fixture.CreateDbContext();
        Assert.Equal(1, await read.RefTests.CountAsync(t => t.Status == RefTestStatus.Pending && !t.IsAnonymized, Cancellation));
        Assert.Equal(approve ? 0 : 1, await read.RefTests.CountAsync(t => t.IsAnonymized, Cancellation));
        Assert.Equal(approve ? 1 : 0, await read.RefTests.CountAsync(t => t.Status == RefTestStatus.PendingApproval, Cancellation));
    }

    [Fact]
    public async Task A_worker_claim_during_commit_keeps_its_lease_without_a_replacement_invitation()
    {
        using var fixture = ScheduleFixture();
        await CreateWithoutMailAsync(fixture);
        await using var seed = fixture.CreateDbContext();
        var attempt = await seed.RefTests.FirstAsync(Cancellation);
        attempt.RegenerateToken();
        var protection = new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        var jobs = new JobEnqueueService(seed, protection, NullLogger<JobEnqueueService>.Instance, fixture);
        await jobs.EnqueueInvitationEmailAsync(attempt, intent: InvitationIntent.Manual, cancellationToken: Cancellation);
        var id = (await seed.Jobs.SingleAsync(Cancellation)).Id;
        var lease = TimeSpan.FromMinutes(5);

        await AssertLostScheduleEditAsync(fixture, async () =>
        {
            await using var worker = fixture.CreateDbContext();
            var store = new EfJobQueueStore(worker, NullLogger<EfJobQueueStore>.Instance, fixture);
            Assert.NotNull(await store.ClaimJobAsync(id, 3, lease, Cancellation));
        }, protection);

        await using var read = fixture.CreateDbContext();
        var job = await read.Jobs.SingleAsync(Cancellation);
        Assert.Equal(id, job.Id);
        Assert.Equal(JobStatus.Processing, job.Status);
        Assert.Equal(fixture.Now.UtcDateTime.Add(lease), job.LockedUntil);
    }

    private static async Task AssertLostScheduleEditAsync(ExamSessionFixture fixture, Func<Task> winner,
        RefTestInvitationTokenProtection? protection = null)
    {
        await using var context = fixture.CreateDbContext();
        var session = await context.ExamSessions.AsNoTracking().SingleAsync(Cancellation);
        protection ??= new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider());
        var jobs = new JobEnqueueService(context, protection, NullLogger<JobEnqueueService>.Instance, fixture);
        await using var unit = new EfRefTestScheduleUnitOfWork(fixture, jobs, protection);
        var handler = new RescheduleRefTestsHandler(unit, Subscriptions(), fixture,
            new RefTestExpirationConfiguration(), _ => Task.FromResult(true));
        var request = new RefTestScheduleRequest(InvitationMode.Disabled, "UTC", fixture.Now.AddDays(1),
            Validity: TimeSpan.FromDays(2));
        var command = new RescheduleRefTestsCommand(session.Id, session.Version, request, null, true);
        var preview = await handler.HandleAsync(command, Cancellation);
        Assert.Null(preview.ErrorCode);
        Assert.False(string.IsNullOrEmpty(preview.PreviewFingerprint));

        // The competing writer commits after the schedule operation has read and staged every row.
        fixture.BeforeSave = winner;
        var lost = await handler.HandleAsync(command with { PreviewFingerprint = preview.PreviewFingerprint }, Cancellation);
        Assert.Null(fixture.BeforeSave);
        Assert.Equal("REFTEST_SCHEDULE_CONFLICT", lost.ErrorCode);
        await using var read = fixture.CreateDbContext();
        var saved = await read.ExamSessions.SingleAsync(Cancellation);
        Assert.Equal(session.Settings.Schedule, saved.Settings.Schedule);
        Assert.Equal(session.Settings.ScheduleRevision, saved.Settings.ScheduleRevision);
        Assert.All(await read.RefTests.ToListAsync(Cancellation), attempt =>
        {
            Assert.Equal(session.Settings.Schedule, attempt.Schedule);
            Assert.Equal(1L, attempt.ScheduleRevision);
        });
        Assert.False(await read.AuditEvents.AnyAsync(e =>
            e.Type == "ExamSessionScheduleChanged" || e.Type == "RefTestScheduleChanged", Cancellation));
    }

    [Fact]
    public async Task Rejected_consent_and_expired_links_leave_the_roster_open()
    {
        using var fixture = ScheduleFixture();
        var credentials = await SeedAsync(fixture, 1, accept: false);
        await using var context = fixture.CreateDbContext();
        await Assert.ThrowsAsync<RefTestValidationException>(() => StartAsync(context, credentials[0], fixture));
        fixture.Now = fixture.Now.AddDays(8);
        await Assert.ThrowsAsync<RefTestExpiredException>(() => StartAsync(context, credentials[0], fixture));
        await using var read = fixture.CreateDbContext();
        Assert.Null((await read.ExamSessions.SingleAsync(Cancellation)).RosterLockedAtUtc);
        Assert.Equal(RefTestStatus.Expired, (await read.RefTests.SingleAsync(Cancellation)).Status);
        Assert.False(await read.AuditEvents.AnyAsync(e => e.Type == "ExamSessionRosterLocked", Cancellation));
    }

    [Fact]
    public async Task Winning_close_blocks_a_start_without_replaying_the_lost_audit_events()
    {
        using var fixture = ScheduleFixture();
        var credentials = await SeedAsync(fixture, 1);
        fixture.BeforeSave = async () =>
        {
            await using var winner = fixture.CreateDbContext();
            var session = await winner.ExamSessions.SingleAsync(Cancellation);
            var deadline = session.Settings.Schedule!.StartBeforeUtc;
            fixture.Now = deadline;
            var window = SessionPublicationWindow.Calculate(deadline, [new(deadline, RefTestStatus.Pending)]);
            winner.SessionPublicationCycles.Add(session.ClosePublication(window, deadline));
            await winner.SaveChangesAsync(Cancellation);
        };

        await AssertDeniedRetryAsync<RefTestExpiredException>(fixture, credentials[0]);
        await using var read = fixture.CreateDbContext();
        Assert.Equal(RefTestStatus.Pending, (await read.RefTests.SingleAsync(Cancellation)).Status);
        Assert.Equal(fixture.Now.UtcDateTime, (await read.ExamSessions.SingleAsync(Cancellation)).PublicationClosedAtUtc);
        Assert.Single(await read.SessionPublicationCycles.ToListAsync(Cancellation));
    }

    [Fact]
    public async Task Simultaneous_starts_commit_both_attempts_but_lock_once_and_keep_lock_on_reset()
    {
        using var fixture = ScheduleFixture();
        var credentials = await SeedAsync(fixture, 2);
        await using var first = fixture.CreateDbContext();
        var winningTime = fixture.Now.AddSeconds(1);
        fixture.BeforeSave = async () =>
        {
            await using var second = fixture.CreateDbContext();
            fixture.Now = winningTime;
            await StartAsync(second, credentials[1], fixture);
            fixture.Now = winningTime.AddSeconds(1);
        };
        await StartAsync(first, credentials[0], fixture);
        await StartAsync(first, credentials[0], fixture);

        await using var read = fixture.CreateDbContext();
        var session = await read.ExamSessions.SingleAsync(Cancellation);
        Assert.Equal(winningTime.UtcDateTime, session.RosterLockedAtUtc);
        Assert.Equal(3L, session.PublicationRevision);
        Assert.Equal(fixture.Now.UtcDateTime, session.NextPublicationCheckUtc);
        Assert.Equal(2, await read.RefTests.CountAsync(t => t.Status == RefTestStatus.InProgress, Cancellation));
        Assert.Equal(1, await read.AuditEvents.CountAsync(e => e.Type == "ExamSessionRosterLocked", Cancellation));
        Assert.Equal(2, await read.AuditEvents.CountAsync(e => e.Type == "RefTestStarted", Cancellation));

        foreach (var test in await read.RefTests.ToListAsync(Cancellation))
            test.SoftReset();
        await read.SaveChangesAsync(Cancellation);
        var add = new AddExamSessionEntriesCommand(session.Id, Guid.NewGuid(), session.Version, [Row()]);
        await Error(ExamSessionSubmissionError.Locked, () => fixture.Handler().HandleAsync(add, Cancellation));
        read.ChangeTracker.Clear();
        Assert.Equal(winningTime.UtcDateTime, (await read.ExamSessions.SingleAsync(Cancellation)).RosterLockedAtUtc);
    }

    [Fact]
    public async Task First_start_beats_a_stale_addition_and_rolls_back_its_entire_submission()
    {
        using var fixture = ScheduleFixture();
        var credentials = await SeedAsync(fixture, 1);
        await using var read = fixture.CreateDbContext();
        var session = await read.ExamSessions.AsNoTracking().SingleAsync(Cancellation);
        var add = new AddExamSessionEntriesCommand(session.Id, Guid.NewGuid(), session.Version, [Row()]);
        fixture.BeforeSave = async () =>
        {
            await using var start = fixture.CreateDbContext();
            await StartAsync(start, credentials[0], fixture);
        };

        await Error(ExamSessionSubmissionError.Conflict, () => fixture.Handler().HandleAsync(add, Cancellation));
        await fixture.AssertSingleSubmissionAsync(1);
        Assert.NotNull((await read.ExamSessions.SingleAsync(Cancellation)).RosterLockedAtUtc);
        Assert.Equal(1, await read.AuditEvents.CountAsync(e => e.Type == "ExamSessionEntryAdded", Cancellation));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Start_after_a_winning_addition_rechecks_the_current_session_version_and_time(bool expires)
    {
        using var fixture = ScheduleFixture();
        var credentials = await SeedAsync(fixture, 1);
        await using var context = fixture.CreateDbContext();
        var session = await context.ExamSessions.AsNoTracking().SingleAsync(Cancellation);
        var add = new AddExamSessionEntriesCommand(session.Id, Guid.NewGuid(), session.Version, [Row()]);
        fixture.BeforeSave = async () =>
        {
            await fixture.Handler().HandleAsync(add, Cancellation);
            if (expires)
                fixture.Now = fixture.Now.AddDays(8);
        };
        if (expires)
            await Assert.ThrowsAsync<RefTestExpiredException>(() => StartAsync(context, credentials[0], fixture));
        else
            await StartAsync(context, credentials[0], fixture);
        await using var read = fixture.CreateDbContext();
        Assert.Equal(2, await read.RefTests.CountAsync(Cancellation));
        var expected = expires ? RefTestStatus.Expired : RefTestStatus.InProgress;
        Assert.Equal(1, await read.RefTests.CountAsync(t => t.Status == expected, Cancellation));
        Assert.Equal(!expires, (await read.ExamSessions.SingleAsync(Cancellation)).RosterLockedAtUtc.HasValue);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Start_revalidates_credentials_and_consent_after_a_lost_write(bool rotate)
    {
        using var fixture = ScheduleFixture();
        var credentials = await SeedAsync(fixture, 1);
        fixture.BeforeSave = async () =>
        {
            await using var other = fixture.CreateDbContext();
            var attempt = await other.RefTests.SingleAsync(Cancellation);
            if (rotate)
                attempt.RegenerateToken();
            else
                attempt.AcceptPrivacyNotice("different", fixture.Now.UtcDateTime);
            await other.SaveChangesAsync(Cancellation);
        };
        if (rotate)
            await AssertDeniedRetryAsync<RefTestNotFoundException>(fixture, credentials[0]);
        else
            await AssertDeniedRetryAsync<PrivacyNoticeChangedException>(fixture, credentials[0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task A_winning_reschedule_blocks_the_retry_before_opening_and_at_the_new_cutoff(bool atCutoff)
    {
        using var fixture = new ExamSessionFixture { Now = new DateTimeOffset(2031, 2, 1, 8, 0, 0, TimeSpan.Zero) };
        var credentials = await SeedAsync(fixture, 1);
        var replacement = new RefTestSchedule(InvitationMode.AsSoonAsEligible, null,
            fixture.Now.AddHours(1).UtcDateTime, fixture.Now.AddHours(2).UtcDateTime, "UTC");
        fixture.BeforeSave = async () =>
        {
            await using var winner = fixture.CreateDbContext();
            var session = await winner.ExamSessions.SingleAsync(Cancellation);
            var attempt = await winner.RefTests.SingleAsync(Cancellation);
            session.ReplaceSchedule(replacement);
            attempt.ChangeSchedule(attempt.Schedule!, replacement, fixture.Now.UtcDateTime);
            await winner.SaveChangesAsync(Cancellation);
            if (atCutoff)
                fixture.Now = replacement.StartBeforeUtc;
        };

        if (atCutoff)
            await AssertDeniedRetryAsync<RefTestExpiredException>(fixture, credentials[0]);
        else
            await AssertDeniedRetryAsync<RefTestValidationException>(fixture, credentials[0]);

        await using var read = fixture.CreateDbContext();
        Assert.Equal(replacement, (await read.ExamSessions.SingleAsync(Cancellation)).Settings.Schedule);
        var saved = await read.RefTests.SingleAsync(Cancellation);
        Assert.Equal(replacement, saved.Schedule);
        Assert.Equal(atCutoff ? RefTestStatus.Expired : RefTestStatus.Pending, saved.Status);
    }

    [Fact]
    public async Task A_pending_browser_credential_cannot_outlive_its_expiry_during_a_start_retry()
    {
        using var fixture = new ExamSessionFixture { Now = new DateTimeOffset(2031, 2, 1, 8, 0, 0, TimeSpan.Zero) };
        await SeedAsync(fixture, 1);
        var tokens = new RefTestSessionTokenService(new EphemeralDataProtectionProvider(), fixture);
        await using var read = fixture.CreateDbContext();
        var credential = tokens.Create(await read.RefTests.AsNoTracking().SingleAsync(Cancellation));
        Assert.True(tokens.TryUnprotect(credential, out var claims));
        fixture.BeforeSave = async () =>
        {
            await using var winner = fixture.CreateDbContext();
            var attempt = await winner.RefTests.SingleAsync(Cancellation);
            attempt.SendInvitation(fixture.Now.UtcDateTime);
            await winner.SaveChangesAsync(Cancellation);
            fixture.Now = claims!.ExpiresAt;
        };

        await AssertDeniedRetryAsync<RefTestNotFoundException>(fixture, credential, tokens);
        Assert.Equal(RefTestStatus.Pending, (await read.RefTests.SingleAsync(Cancellation)).Status);
    }

    [Fact]
    public async Task Standalone_start_reloads_after_concurrent_withdrawal_and_refuses_the_old_link()
    {
        using var fixture = new ExamSessionFixture { Now = new DateTimeOffset(2031, 2, 1, 8, 0, 0, TimeSpan.Zero) };
        var title = RefTestTitle.Create("Standalone");
        var attempt = RefTest.Create(title.Id, Participant.FirstName, Participant.LastName, Participant.Email,
            1, 30, ["q"], false, false, now: fixture.Now.UtcDateTime);
        await using var seed = fixture.CreateDbContext();
        seed.AddRange(title, attempt);
        await seed.SaveChangesAsync(Cancellation);
        await PrivacyNoticeTestData.ConfirmAsync(seed, attempt, fixture.Now.UtcDateTime);
        fixture.BeforeSave = async () =>
        {
            await using var winner = fixture.CreateDbContext();
            (await winner.RefTests.SingleAsync(Cancellation)).Anonymize(fixture.Now.UtcDateTime);
            await winner.SaveChangesAsync(Cancellation);
        };

        await AssertDeniedRetryAsync<RefTestNotFoundException>(fixture, attempt.GetIssuedToken());
        Assert.True((await seed.RefTests.AsNoTracking().SingleAsync(Cancellation)).IsAnonymized);
    }

    private static async Task AssertDeniedRetryAsync<TException>(
        ExamSessionFixture fixture, string token, IRefTestSessionTokenService? tokens = null)
        where TException : Exception
    {
        var published = new List<string>();
        var subscriptions = DispatchProxy.Create<IRefTestSubscriptionService, ServiceProxy>();
        ((ServiceProxy)(object)subscriptions).Call = (method, _) =>
        {
            published.Add(method);
            return Task.CompletedTask;
        };
        await using var first = fixture.CreateDbContext();
        var receipt = await first.RefTestNoticeEvidence.Select(e => e.Id).SingleAsync(Cancellation);
        await Assert.ThrowsAsync<TException>(() => RefTestLifecycleMutations.StartRefTestAsync(
            token, first, new RefTestExpirationConfiguration(),
            tokens ?? new RefTestSessionTokenService(new EphemeralDataProtectionProvider(), fixture),
            subscriptions, Cancellation, fixture, receipt));

        Assert.Null(fixture.BeforeSave);
        Assert.DoesNotContain(nameof(IRefTestSubscriptionService.PublishRefTestStartedAsync), published);
        await using var read = fixture.CreateDbContext();
        var saved = await read.RefTests.SingleAsync(Cancellation);
        Assert.Null(saved.StartedAt);
        Assert.False(await read.RefTestNoticeEvidence.AnyAsync(e => e.StartedAtUtc != null, Cancellation));
        if (saved.ExamSessionEntryId.HasValue)
            Assert.Null((await read.ExamSessions.SingleAsync(Cancellation)).RosterLockedAtUtc);
        Assert.False(await read.AuditEvents.AnyAsync(
            e => e.Type == "ExamSessionRosterLocked" || e.Type == "RefTestStarted", Cancellation));
    }
}

internal static class SessionStartFixture
{
    internal static async Task<string[]> SeedAsync(ExamSessionFixture fixture, int count, bool accept = true)
    {
        await fixture.Handler().HandleAsync(Create(count), Cancellation);
        await using var context = fixture.CreateDbContext();
        await PrivacyNoticeTestData.EnsurePublishedAsync(context, fixture.Now.UtcDateTime);
        var attempts = await context.RefTests.ToListAsync(Cancellation);
        foreach (var attempt in attempts)
            attempt.RegenerateToken();
        await context.SaveChangesAsync(Cancellation);
        if (accept)
        {
            foreach (var attempt in attempts)
                await PrivacyNoticeTestData.ConfirmAsync(context, attempt, fixture.Now.UtcDateTime);
        }
        return attempts.Select(attempt => attempt.GetIssuedToken()).ToArray();
    }

    internal static IRefTestSubscriptionService Subscriptions() =>
        DispatchProxy.Create<IRefTestSubscriptionService, RefTestAtomicMutationTests.NoOpSubscriptionServiceProxy>();

    internal static async Task StartAsync(RefTestManagementContext context, string token, TimeProvider clock)
    {
        var receipt = await (from test in context.RefTests.WithParticipantToken(token)
                             join proof in context.RefTestNoticeEvidence on test.Id equals proof.RefTestId
                             where proof.StartedAtUtc == null && proof.OfferedRevision != null &&
                                   proof.Purpose == NoticePurpose.Confirmation
                             orderby proof.OfferedRevision descending
                             select (Guid?)proof.Id).FirstOrDefaultAsync(Cancellation);
        await RefTestLifecycleMutations.StartRefTestAsync(
            token, context, new RefTestExpirationConfiguration(),
            new RefTestSessionTokenService(new EphemeralDataProtectionProvider(), clock),
            Subscriptions(), Cancellation, clock, receipt);
    }
}
