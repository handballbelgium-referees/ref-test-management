using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.ExamSessions;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Hosting.BackgroundServices;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Handball.Belgium.RefTestManagement.Infrastructure.Queries;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionFixture;
using static Handball.Belgium.RefTestManagement.UnitTests.SessionStartFixture;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ExamSessionPrivacyTests
{
    [Fact]
    public async Task Identity_is_fixed_even_before_lock_but_an_individual_extension_still_works()
    {
        using var fixture = new ExamSessionFixture();
        var credentials = await SeedAsync(fixture, 2);
        await using var context = fixture.CreateDbContext();
        var attempt = await context.RefTests.FirstAsync(Cancellation);
        attempt.SendInvitation(fixture.Now.UtcDateTime);
        await context.SaveChangesAsync(Cancellation);
        var original = attempt.Token;
        var jobs = new JobEnqueueService(context, new RefTestInvitationTokenProtection(new EphemeralDataProtectionProvider()),
            NullLogger<JobEnqueueService>.Instance, fixture);
        var unit = new EfRefTestUnitOfWork(context, jobs, fixture);
        var keys = new EphemeralDataProtectionProvider();
        var corrections = new EfRecipientCorrectionUnitOfWork(fixture, new RefTestInvitationTokenProtection(keys),
            keys, fixture, new(), new());
        await Assert.ThrowsAsync<InvalidRefTestStatusException>(() => RefTestUpdateHandler.UpdateDetailsAsync(
            new(attempt.Id, "Changed", "Fixture", "changed@example.invalid", attempt.Version, true, false),
            corrections, Cancellation));
        Assert.False(context.ChangeTracker.HasChanges());
        Assert.True(original == attempt.Token);
        Assert.Equal(Participant.Email, attempt.Email);
        Assert.Equal(2, await context.Jobs.CountAsync(Cancellation));

        await StartAsync(context, credentials[0], fixture);
        var pending = await context.RefTests.SingleAsync(t => t.Status == RefTestStatus.Pending, Cancellation);
        await Assert.ThrowsAsync<InvalidRefTestStatusException>(() => RefTestUpdateHandler.UpdateDetailsAsync(
            new(pending.Id, "Changed", "Fixture", "changed@example.invalid", pending.Version, true, false),
            corrections, Cancellation));
        Assert.False(context.ChangeTracker.HasChanges());
        var started = await context.RefTests.SingleAsync(t => t.Status == RefTestStatus.InProgress, Cancellation);
        var revision = (await context.ExamSessions.AsNoTracking().SingleAsync(Cancellation)).PublicationRevision;
        fixture.Now = fixture.Now.AddSeconds(5);
        await RefTestUpdateHandler.ExtendTimeAsync(started.Id, 5, Subscriptions(), fixture, unit, Cancellation);
        await using var read = fixture.CreateDbContext();
        Assert.Equal(35, (await read.RefTests.SingleAsync(t => t.Id == started.Id, Cancellation)).MaxTimeInMinutes);
        Assert.Equal(30, (await read.RefTests.SingleAsync(t => t.Id == pending.Id, Cancellation)).MaxTimeInMinutes);
        var changed = await read.ExamSessions.SingleAsync(Cancellation);
        Assert.NotNull(changed.RosterLockedAtUtc);
        Assert.True(changed.PublicationRevision > revision);
        Assert.Equal(fixture.Now.UtcDateTime, changed.NextPublicationCheckUtc);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Withdrawal_cancels_outstanding_deliveries_without_forgetting_prior_exposure(bool auditCollision)
    {
        using var fixture = new ExamSessionFixture();
        var credentials = await SeedAsync(fixture, 1);
        await using var context = fixture.CreateDbContext();
        await StartAsync(context, credentials[0], fixture);
        var test = await context.RefTests.SingleAsync(Cancellation);
        var session = await context.ExamSessions.SingleAsync(Cancellation);
        var completed = fixture.Now.AddMinutes(1).UtcDateTime;
        test.Complete(2, 2, 2, 100, [], [], [], now: completed);
        var key = test.CompletionId!.Value;
        var deadline = session.Settings.Schedule!.StartBeforeUtc;
        var window = SessionPublicationWindow.Calculate(deadline, [new(deadline, RefTestStatus.Completed)]);
        context.SessionPublicationCycles.Add(session.ClosePublication(window, deadline));
        session.MarkAnswerKeyExposed();
        test.ApplyPublication(new(key, new(completed, PublicationTrigger.Completion, 1),
            new(deadline, PublicationTrigger.SessionClose, 1)));
        var accepted = new ResultDeliveryIntent(test.Id, key, PublicationContent.Score, completed, completed);
        accepted.StartDispatch(completed);
        accepted.Accept(completed);
        var queued = new ResultDeliveryIntent(test.Id, key, PublicationContent.FullReview, deadline, deadline);
        var sending = new ResultDeliveryIntent(test.Id, key, PublicationContent.FullReview, deadline, deadline, Guid.NewGuid());
        sending.StartDispatch(deadline);
        context.ResultDeliveryIntents.AddRange(accepted, queued, sending);
        await context.SaveChangesAsync(Cancellation);
        var revision = session.PublicationRevision;

        fixture.Now = deadline.AddSeconds(1);
        if (auditCollision)
            fixture.BeforeSave = () => throw new DbUpdateException("Competing audit version",
                [context.Entry(context.AuditEvents.Local.First(e => context.Entry(e).State == EntityState.Added))]);
        await new RefTestPrivacyErasureService(context, fixture)
            .EraseAsync(test, ErasureInitiator.Participant, Cancellation);

        await using var read = fixture.CreateDbContext();
        var saved = await read.ExamSessions.SingleAsync(Cancellation);
        Assert.True(saved.AnswerKeyExposed);
        Assert.True(saved.PublicationRevision > revision);
        Assert.Null(saved.NextPublicationCheckUtc);
        Assert.True((await read.RefTests.SingleAsync(Cancellation)).IsAnonymized);
        var deliveries = await read.ResultDeliveryIntents.ToDictionaryAsync(i => i.Id, Cancellation);
        Assert.Equal(ResultDeliveryStatus.Accepted, deliveries[accepted.Id].Status);
        Assert.Equal(ResultDeliveryStatus.Canceled, deliveries[queued.Id].Status);
        Assert.Equal(ResultDeliveryStatus.Reconciliation, deliveries[sending.Id].Status);
    }

    [Theory]
    [InlineData(true, ExamEntryDisposition.Withdrawn)]
    [InlineData(false, ExamEntryDisposition.Anonymized)]
    public async Task Completed_erasure_keeps_the_result_and_distinguishes_withdrawal_from_retention(
        bool withdrawn, ExamEntryDisposition expected)
    {
        using var fixture = new ExamSessionFixture();
        var credentials = await SeedAsync(fixture, 1);
        await using var context = fixture.CreateDbContext();
        await StartAsync(context, credentials[0], fixture);
        var attempt = await context.RefTests.SingleAsync(Cancellation);
        var original = attempt.Token;
        attempt.Complete(2, 2, 2, 100, [], [], [], now: fixture.Now.AddMinutes(1).UtcDateTime);
        await context.SaveChangesAsync(Cancellation);
        fixture.Now = fixture.Now.AddDays(2);
        var service = new RefTestPrivacyErasureService(context, fixture);
        if (withdrawn)
            await service.EraseAsync(attempt, ErasureInitiator.Participant, Cancellation);
        else
            Assert.True(await service.EraseIfDueForRetentionAsync(attempt.Id, fixture.Now.UtcDateTime, Cancellation));

        await using var read = fixture.CreateDbContext();
        var erased = await read.RefTests.AsNoTracking().SingleAsync(Cancellation);
        Assert.True(erased.IsAnonymized);
        Assert.Null(erased.EmailLookupKey);
        Assert.Null(erased.ProtectedInvitationToken);
        Assert.True(original != erased.Token);
        Assert.Equal(100, erased.Percentage);
        Assert.Equal(JobStatus.Cancelled, (await read.Jobs.SingleAsync(Cancellation)).Status);
        var entry = await read.ExamSessionEntries.AsNoTracking().SingleAsync(Cancellation);
        Assert.Equal(fixture.Now.UtcDateTime,
            (await read.ExamSessions.AsNoTracking().SingleAsync(Cancellation)).NextPublicationCheckUtc);
        Assert.Equal(expected, entry.Disposition);
        Assert.Equal(entry.Id, erased.ExamSessionEntryId);
        AssertCleared(entry);
        var excluded = await ExamSessionQueries.Roster(read, entry.SessionId, includeResults: true).SingleAsync(Cancellation);
        Assert.True(excluded.Excluded);
        Assert.Null(excluded.Percentage);
        Assert.Null(excluded.PassingPercentage);
        Assert.Null(excluded.ScoringOutcome);
        var summary = await ExamSessionQueries.Summary(read, entry.SessionId, includeResults: true).SingleAsync(Cancellation);
        Assert.Equal(0, summary.GradedCount);
        Assert.Null(summary.MeanPercentage);

        await service.EraseAndDeleteAsync(attempt, ErasureInitiator.Operator, Cancellation);
        Assert.False(await read.RefTests.AnyAsync(Cancellation));
        var retained = await read.ExamSessionEntries.SingleAsync(Cancellation);
        Assert.Equal(withdrawn ? ExamEntryDisposition.Withdrawn : ExamEntryDisposition.Removed, retained.Disposition);
        Assert.Equal(entry.Id, retained.Id);
        Assert.NotNull((await read.ExamSessions.SingleAsync(Cancellation)).RosterLockedAtUtc);
    }

    [Fact]
    public async Task Locked_roster_rejects_a_substitute_but_allows_the_original_failed_participant()
    {
        using var fixture = new ExamSessionFixture { FailInvitation = 2 };
        var credentials = await SeedAsync(fixture, 2);
        await using var context = fixture.CreateDbContext();
        await StartAsync(context, credentials[0], fixture);
        var failed = await context.ExamSessionEntries.AsNoTracking().SingleAsync(e => e.Failure != null, Cancellation);
        var substitute = new ExamSessionRetryRow(failed.Id, failed.Version, Participant with { LastName = "Changed" });
        var retry = new RetryExamSessionEntriesCommand(failed.SessionId, Guid.NewGuid(), [substitute]);
        await Error(ExamSessionSubmissionError.RetryUnavailable, () => fixture.Handler().HandleAsync(retry, Cancellation));
        Assert.Equal(1, await context.RefTests.CountAsync(Cancellation));
        Assert.Equal(1, await context.Jobs.CountAsync(Cancellation));

        var current = await context.ExamSessionEntries.AsNoTracking().SingleAsync(e => e.Id == failed.Id, Cancellation);
        fixture.Now = fixture.Now.AddMinutes(1);
        var correct = new RetryExamSessionEntriesCommand(failed.SessionId, Guid.NewGuid(),
            [new ExamSessionRetryRow(failed.Id, current.Version, Participant)]);
        Assert.Equal(1, (await fixture.Handler().HandleAsync(correct, Cancellation)).Accepted);
        Assert.Equal(2, await context.RefTests.CountAsync(Cancellation));
        Assert.Equal(1, await context.RefTests.CountAsync(t => t.Status == RefTestStatus.InProgress, Cancellation));
        Assert.NotNull((await context.ExamSessions.AsNoTracking().SingleAsync(Cancellation)).RosterLockedAtUtc);
    }

    [Fact]
    public async Task Erasure_cannot_report_success_using_a_snapshot_deleted_by_another_writer()
    {
        using var fixture = new ExamSessionFixture();
        await SeedAsync(fixture, 1);
        await using var worker = fixture.CreateDbContext();
        var stale = await worker.RefTests.SingleAsync(Cancellation);
        await using var staff = fixture.CreateDbContext();
        await new RefTestPrivacyErasureService(staff, fixture).EraseAndDeleteAsync(
            await staff.RefTests.SingleAsync(Cancellation), ErasureInitiator.Operator, Cancellation);
        var erasure = new RefTestPrivacyErasureService(worker, fixture);
        await Assert.ThrowsAsync<RefTestNotFoundException>(() =>
            erasure.EraseAsync(stale, ErasureInitiator.Participant, Cancellation));
        Assert.False(await erasure.EraseIfDueForRetentionAsync(stale.Id, fixture.Now.UtcDateTime, Cancellation));
        Assert.Equal(ExamEntryDisposition.Removed, (await worker.ExamSessionEntries.SingleAsync(Cancellation)).Disposition);
    }

    [Fact]
    public async Task Staff_deletion_leaves_anonymous_membership_and_replay_cannot_recreate_the_test()
    {
        using var fixture = new ExamSessionFixture();
        var command = Create(1);
        var created = await fixture.Handler().HandleAsync(command, Cancellation);
        await using var context = fixture.CreateDbContext();
        var attempt = await context.RefTests.SingleAsync(Cancellation);
        await new RefTestPrivacyErasureService(context, fixture)
            .EraseAndDeleteAsync(attempt, ErasureInitiator.Operator, Cancellation);
        Assert.True((await fixture.Handler().HandleAsync(command, Cancellation)).Replayed);
        await Error(ExamSessionSubmissionError.RetryUnavailable,
            () => fixture.Handler().HandleAsync(Retry(created, 0), Cancellation));

        await using var read = fixture.CreateDbContext();
        var entry = await read.ExamSessionEntries.SingleAsync(Cancellation);
        Assert.Equal(ExamEntryDisposition.Removed, entry.Disposition);
        AssertCleared(entry);
        Assert.False(await read.RefTests.AnyAsync(Cancellation));
        Assert.Equal(JobStatus.Cancelled, (await read.Jobs.SingleAsync(Cancellation)).Status);
        Assert.Equal(1, await read.AuditEvents.CountAsync(e => e.Type == "ExamSessionEntryRemoved", Cancellation));
    }

    [Fact]
    public async Task Cleanup_clears_a_bounded_page_including_cooldowns_only_at_the_seven_day_deadline()
    {
        using var fixture = new ExamSessionFixture { RequiresApproval = true, FailApproval = true };
        foreach (var size in new[] { 200, 200, 101 })
            await fixture.Handler().HandleAsync(Create(size), Cancellation);
        await using var context = fixture.CreateDbContext();
        var entry = await context.ExamSessionEntries.FirstAsync(Cancellation);
        entry.RejectMatch(fixture.Now.AddMinutes(1).UtcDateTime, fixture.Now.UtcDateTime);
        await context.SaveChangesAsync(Cancellation);
        context.ChangeTracker.Clear();
        var due = fixture.Now.AddDays(7).UtcDateTime;
        Assert.Equal(0, await PrivacyWithdrawalCleanupService.ClearExpiredExamSessionMatchesAsync(
            context, due.AddTicks(-1), Cancellation));
        Assert.Equal(500, await PrivacyWithdrawalCleanupService.ClearExpiredExamSessionMatchesAsync(context, due, Cancellation));
        Assert.Equal(1, await context.ExamSessionEntries.CountAsync(e => e.ProtectedMatch != null, Cancellation));
        Assert.Equal(1, await PrivacyWithdrawalCleanupService.ClearExpiredExamSessionMatchesAsync(context, due, Cancellation));
        Assert.Equal(0, await PrivacyWithdrawalCleanupService.ClearExpiredExamSessionMatchesAsync(context, due, Cancellation));

        await using var read = fixture.CreateDbContext();
        Assert.All(await read.ExamSessionEntries.ToListAsync(Cancellation), AssertCleared);
        Assert.Equal(501, await read.AuditEvents.CountAsync(e => e.Type == "ExamSessionEntryRetryExpired", Cancellation));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Expiry_sweep_and_retry_only_commit_the_winner(bool sweepFirst)
    {
        using var fixture = new ExamSessionFixture { FailInvitation = 1 };
        var created = await fixture.Handler().HandleAsync(Create(1), Cancellation);
        fixture.FailInvitation = 0;
        var retry = Retry(created, 0);
        await using var cleanup = fixture.CreateDbContext();
        var due = fixture.Now.AddDays(7).UtcDateTime;
        fixture.Now = fixture.Now.AddDays(7).AddSeconds(-1);
        Task<int> Sweep() => PrivacyWithdrawalCleanupService.ClearExpiredExamSessionMatchesAsync(cleanup, due, Cancellation);
        if (sweepFirst)
        {
            fixture.BeforeSave = async () => Assert.Equal(1, await Sweep());
            await Error(ExamSessionSubmissionError.RetryUnavailable,
                () => fixture.Handler().HandleAsync(retry, Cancellation));
        }
        else
        {
            fixture.BeforeSave = async () => Assert.Equal(1, (await fixture.Handler().HandleAsync(retry, Cancellation)).Accepted);
            Assert.Equal(0, await Sweep());
        }

        await using var read = fixture.CreateDbContext();
        var entry = await read.ExamSessionEntries.SingleAsync(Cancellation);
        AssertCleared(entry);
        Assert.Equal(sweepFirst, entry.Failure.HasValue);
        Assert.Equal(sweepFirst ? 0 : 1, await read.RefTests.CountAsync(Cancellation));
        Assert.Equal(sweepFirst ? 0 : 1, await read.Jobs.CountAsync(Cancellation));
        Assert.Equal(sweepFirst ? 1 : 0, await read.AuditEvents.CountAsync(e => e.Type == "ExamSessionEntryRetryExpired", Cancellation));
    }

    private static void AssertCleared(ExamSessionEntry entry)
    {
        Assert.Null(entry.ProtectedMatch);
        Assert.Null(entry.EmailLookupKey);
        Assert.Null(entry.RetryExpiresAtUtc);
        Assert.Null(entry.RetryBlockedUntilUtc);
        Assert.Equal(0, entry.RejectedMatchCount);
    }
}
