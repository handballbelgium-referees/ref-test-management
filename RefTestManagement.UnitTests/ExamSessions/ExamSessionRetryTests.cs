using Handball.Belgium.RefTestManagement.Application.ExamSessions;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.Security;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.DataProtection.KeyManagement;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionFixture;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ExamSessionRetryTests
{
    [Fact]
    public async Task Recovery_keeps_approval_pending_without_staging_a_notice_during_an_outage()
    {
        using var fixture = new ExamSessionFixture { FailInvitation = 1 };
        var created = await fixture.Handler().HandleAsync(Create(1), Cancellation);
        Assert.Equal(0, created.Accepted);
        fixture.RequiresApproval = true;
        var unavailable = new CreationSettings(null);
        var retry = Retry(created, 0);
        var recovered = await fixture.Handler(settingsReader: unavailable).HandleAsync(retry, Cancellation);
        Assert.Equal(1, recovered.Accepted);
        Assert.True((await fixture.Handler(settingsReader: unavailable).HandleAsync(retry, Cancellation)).Replayed);
        Assert.Equal(1, unavailable.Reads);
        await using var db = fixture.CreateDbContext();
        Assert.Equal(RefTestStatus.PendingApproval, (await db.RefTests.SingleAsync(Cancellation)).Status);
        Assert.False(await db.Jobs.AnyAsync(Cancellation));
    }

    [Fact]
    public async Task Retry_uses_confirmed_policies_and_deadline_even_during_a_settings_outage()
    {
        using var fixture = new ExamSessionFixture { FailInvitation = 1 };
        var values = SettingsBaseline.Default.Values with
        {
            ValiditySeconds = 3601,
            Scoring = SettingsBaseline.Default.Values.Scoring with { PassingPercentage = 69 },
            Session = new PublicationRules(PublicationMode.SessionClose, PublicationMode.Manual)
        };
        var reader = new CreationSettings(values);
        var created = await fixture.Handler(settingsReader: reader).HandleAsync(Create(1), Cancellation);
        Assert.Equal(0, created.Accepted);
        fixture.FailInvitation = 0;
        reader.Values = null;
        var result = await fixture.Handler(settingsReader: reader).HandleAsync(Retry(created, 0), Cancellation);
        Assert.Equal(1, result.Accepted);
        Assert.Equal(1, reader.Reads);
        await using var db = fixture.CreateDbContext();
        var attempt = await db.RefTests.SingleAsync(Cancellation);
        Assert.Equal(3601L, attempt.ScheduleValiditySeconds);
        Assert.Equal(values.Scoring, attempt.ScoringPolicy!.Rules);
        Assert.Equal(values.Session, attempt.PublicationPolicy!.Rules);
    }

    [Fact]
    public async Task Recovery_inherits_the_remaining_hour_and_closure_never_spends_a_retry()
    {
        using var fixture = new ExamSessionFixture
        {
            Now = new DateTimeOffset(2031, 2, 1, 8, 0, 0, TimeSpan.Zero),
            FailApproval = true,
            RequiresApproval = true
        };
        var opening = fixture.Now;
        var cutoff = opening.AddDays(2);
        var schedule = new RefTestScheduleRequest(InvitationMode.AsSoonAsEligible, "UTC", StartBefore: cutoff);
        var command = Create(2, ExamQuestionSelection.RandomPerParticipant);
        command = command with { Setup = command.Setup with { Schedule = schedule } };
        var created = await fixture.Handler().HandleAsync(command, Cancellation);
        Assert.Equal(0, created.Accepted);
        fixture.FailApproval = false;
        fixture.RequiresApproval = false;
        fixture.Now = cutoff.AddHours(-1);
        var retry = Retry(created, 0);
        var recovered = await fixture.Handler().HandleAsync(retry, Cancellation);
        Assert.Equal(1, recovered.Accepted);
        await using var read = fixture.CreateDbContext();
        var attempt = await read.RefTests.SingleAsync(Cancellation);
        Assert.Equal(opening.UtcDateTime, attempt.ScheduledAt);
        Assert.Equal(cutoff.UtcDateTime, attempt.StartBeforeUtc);
        Assert.Equal(fixture.Now.UtcDateTime, (await read.Jobs.SingleAsync(Cancellation)).ExecuteAfter);
        var outstanding = await read.ExamSessionEntries.AsNoTracking().SingleAsync(e => e.Failure != null, Cancellation);

        fixture.Now = cutoff;
        Assert.True((await fixture.Handler().HandleAsync(retry, Cancellation)).Replayed);
        fixture.Authorized = false;
        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => fixture.Handler().HandleAsync(retry, Cancellation));
        fixture.Authorized = true;
        var other = Retry(created, 1);
        var mismatch = other.Rows[0] with { Participant = Participant with { LastName = "Changed" } };
        await Error(ExamSessionSubmissionError.WindowClosed, () =>
            fixture.Handler().HandleAsync(other with { Rows = [mismatch] }, Cancellation));
        await Error(ExamSessionSubmissionError.WindowClosed, () => fixture.Handler().HandleAsync(other, Cancellation));

        var unchanged = await read.ExamSessionEntries.AsNoTracking().SingleAsync(e => e.Failure != null, Cancellation);
        Assert.Equal(outstanding.Version, unchanged.Version);
        Assert.Equal(opening.AddDays(7).UtcDateTime, unchanged.RetryExpiresAtUtc);
        Assert.True(unchanged.ProtectedMatch == outstanding.ProtectedMatch);
        Assert.Equal(0, unchanged.RejectedMatchCount);
        Assert.Null(unchanged.RetryBlockedUntilUtc);
        Assert.Equal(3, fixture.Draws);
        Assert.Equal(1, fixture.Published);
        Assert.Equal(1, await read.RefTests.CountAsync(Cancellation));
        Assert.Equal(1, await read.Jobs.CountAsync(Cancellation));
        Assert.Equal(2, await read.ExamSessionSubmissions.CountAsync(Cancellation));
    }

    [Fact]
    public async Task Retry_after_restart_and_key_rotation_keeps_completed_attempt_and_invitation_unchanged()
    {
        using var fixture = new ExamSessionFixture { FailInvitation = 2 };
        await using var keyStore = new SqliteConnection("Data Source=:memory:");
        await keyStore.OpenAsync(Cancellation);
        ExamSessionCreationOutcome created;
        using (var original = KeyProvider(keyStore))
        {
            await using var database = original.GetRequiredService<RefTestManagementContext>();
            await database.Database.EnsureCreatedAsync(Cancellation);
            created = await fixture.Handler(original.GetRequiredService<IDataProtectionProvider>())
                .HandleAsync(Create(2), Cancellation);
            var now = DateTimeOffset.UtcNow;
            original.GetRequiredService<IKeyManager>().CreateNewKey(now, now.AddDays(90));
        }

        await using var context = fixture.CreateDbContext();
        var session = await context.ExamSessions.SingleAsync(Cancellation);
        var first = await context.RefTests.SingleAsync(Cancellation);
        var jobId = (await context.Jobs.SingleAsync(Cancellation)).Id;
        first.AcceptPrivacyNotice("v1", fixture.Now.UtcDateTime);
        first.Start("v1", fixture.Now.UtcDateTime);
        session.LockRoster(fixture.Now.UtcDateTime);
        first.Complete(2, 2, 2, 100, [], [], [], now: fixture.Now.AddMinutes(1).UtcDateTime);
        await context.SaveChangesAsync(Cancellation);
        context.ChangeTracker.Clear();

        fixture.Now = fixture.Now.AddDays(2);
        fixture.FailInvitation = 0;
        using var reopened = KeyProvider(keyStore);
        var handler = fixture.Handler(reopened.GetRequiredService<IDataProtectionProvider>());
        var retry = Retry(created, 1);
        var success = await handler.HandleAsync(retry, Cancellation);
        Assert.Equal(1, success.Accepted);
        Assert.Equal(created.Rows[1].EntryId, success.Rows.Single().EntryId);
        Assert.True((await handler.HandleAsync(retry, Cancellation)).Replayed);
        await Error(ExamSessionSubmissionError.RetryUnavailable,
            () => handler.HandleAsync(Retry(created, 1), Cancellation));
        Assert.Equal(1, fixture.Draws);

        var attempts = await context.RefTests.ToListAsync(Cancellation);
        var old = Assert.Single(attempts, t => t.Id == first.Id);
        var fresh = Assert.Single(attempts, t => t.Id != first.Id);
        Assert.True(first.Token == old.Token && old.Token != fresh.Token);
        Assert.True(first.ProtectedInvitationToken == old.ProtectedInvitationToken);
        Assert.Equal(first.Version, old.Version);
        Assert.Equal(first.StartedAt, old.StartedAt);
        Assert.Equal(first.CompletedAt, old.CompletedAt);
        Assert.Equal(first.Percentage, old.Percentage);
        Assert.Equal(first.MaxTimeInMinutes, old.MaxTimeInMinutes);
        Assert.Equal(first.QuestionIds.ToArray(), fresh.QuestionIds.ToArray());
        Assert.Null(fresh.StartedAt);
        var jobs = await context.Jobs.ToListAsync(Cancellation);
        Assert.Equal(2, jobs.Count);
        Assert.Contains(jobs, job => job.Id == jobId);
        var entry = await context.ExamSessionEntries.SingleAsync(e => e.Id == created.Rows[1].EntryId, Cancellation);
        Assert.Null(entry.EmailLookupKey);
        Assert.Null(entry.ProtectedMatch);
        Assert.Null(entry.RetryExpiresAtUtc);
    }

    [Fact]
    public async Task Incorrect_identity_blocks_the_batch_and_throttles_only_the_mismatched_entry()
    {
        using var fixture = new ExamSessionFixture { RequiresApproval = true, FailApproval = true };
        var created = await fixture.Handler().HandleAsync(Create(2), Cancellation);
        var bad = Retry(created, 0).Rows[0] with { Participant = Participant with { LastName = "Other" } };
        var mixed = new RetryExamSessionEntriesCommand(created.SessionId, Guid.NewGuid(), [bad, Retry(created, 1).Rows[0]]);
        fixture.FailApproval = false;
        fixture.RequiresApproval = false;
        await Error(ExamSessionSubmissionError.RetryUnavailable, () => fixture.Handler().HandleAsync(mixed, Cancellation));
        await using var context = fixture.CreateDbContext();
        var entries = await context.ExamSessionEntries.AsNoTracking().OrderBy(e => e.Position).ToListAsync(Cancellation);
        var blocked = entries[0];
        Assert.Equal(1, blocked.RejectedMatchCount);
        Assert.Equal(0, entries[1].RejectedMatchCount);
        Assert.Equal(TokenService.HashBytes(PrivacyWithdrawalChallenge.NormalizeEmail(Participant.Email)), blocked.EmailLookupKey);
        Assert.False(await context.RefTests.AnyAsync(Cancellation));
        Assert.False(await context.Jobs.AnyAsync(Cancellation));
        Assert.Equal(1, await context.ExamSessionSubmissions.CountAsync(Cancellation));
        var correct = Retry(created, 0, blocked.Version);
        await Error(ExamSessionSubmissionError.RetryUnavailable, () => fixture.Handler().HandleAsync(correct, Cancellation));
        fixture.Now = fixture.Now.AddMinutes(1);
        await Error(ExamSessionSubmissionError.Conflict, () => fixture.Handler().HandleAsync(Retry(created, 0), Cancellation));
        var result = await fixture.Handler().HandleAsync(correct, Cancellation);
        Assert.Equal(1, result.Accepted);
        Assert.Equal(JobType.InvitationEmail, (await context.Jobs.SingleAsync(Cancellation)).JobType);
    }

    [Fact]
    public async Task Failed_retry_does_not_replace_the_original_check_or_extend_its_deadline()
    {
        using var fixture = new ExamSessionFixture { FailInvitation = 1 };
        var created = await fixture.Handler().HandleAsync(Create(1), Cancellation);
        await using var context = fixture.CreateDbContext();
        var original = await context.ExamSessionEntries.AsNoTracking().SingleAsync(Cancellation);
        fixture.Now = fixture.Now.AddDays(6);
        var retry = Retry(created, 0);
        var again = await fixture.Handler().HandleAsync(retry, Cancellation);
        Assert.Equal(0, again.Accepted);
        var stillFailed = await context.ExamSessionEntries.AsNoTracking().SingleAsync(Cancellation);
        Assert.True(original.ProtectedMatch == stillFailed.ProtectedMatch);
        Assert.Equal(original.RetryExpiresAtUtc, stillFailed.RetryExpiresAtUtc);
        Assert.True(stillFailed.Version > original.Version);

        fixture.Now = fixture.Now.AddDays(1);
        Assert.True((await fixture.Handler().HandleAsync(retry, Cancellation)).Replayed);
        await Error(ExamSessionSubmissionError.RetryUnavailable,
            () => fixture.Handler().HandleAsync(Retry(created, 0, stillFailed.Version), Cancellation));
        Assert.False(await context.RefTests.AnyAsync(Cancellation));
        Assert.False(await context.Jobs.AnyAsync(Cancellation));
    }

    [Fact]
    public async Task Per_person_draw_failure_retries_only_the_missing_row()
    {
        using var fixture = new ExamSessionFixture { FailDraw = 2 };
        var outcome = await fixture.Handler().HandleAsync(Create(3, ExamQuestionSelection.RandomPerParticipant), Cancellation);
        Assert.Equal(ExamEntryFailure.Build, outcome.Rows[1].Failure);
        Assert.Equal(2, outcome.Accepted);
        await fixture.Handler().HandleAsync(Retry(outcome, 1), Cancellation);
        await using var read = fixture.CreateDbContext();
        var attempts = await read.RefTests.ToDictionaryAsync(t => t.ExamSessionEntryId!.Value, Cancellation);
        Assert.Equal(4, fixture.Draws);
        Assert.Equal("draw-1-1", attempts[outcome.Rows[0].EntryId].QuestionIds[0]);
        Assert.Equal("draw-4-1", attempts[outcome.Rows[1].EntryId].QuestionIds[0]);
        Assert.Equal("draw-3-1", attempts[outcome.Rows[2].EntryId].QuestionIds[0]);
        Assert.Equal(3, await read.Jobs.CountAsync(Cancellation));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Concurrent_retries_cannot_create_a_second_attempt_or_invitation(bool sameRequest)
    {
        using var fixture = new ExamSessionFixture { FailInvitation = 1 };
        var created = await fixture.Handler().HandleAsync(Create(1), Cancellation);
        fixture.FailInvitation = 0;
        var retry = Retry(created, 0);
        var competing = sameRequest ? retry : Retry(created, 0);
        fixture.BeforeSave = async () => await fixture.Handler().HandleAsync(competing, Cancellation);
        if (sameRequest)
            Assert.True((await fixture.Handler().HandleAsync(retry, Cancellation)).Replayed);
        else
            await Error(ExamSessionSubmissionError.Conflict, () => fixture.Handler().HandleAsync(retry, Cancellation));

        await using var read = fixture.CreateDbContext();
        Assert.Equal(1, fixture.Published);
        Assert.Equal(1, await read.RefTests.CountAsync(Cancellation));
        Assert.Equal(1, await read.Jobs.CountAsync(Cancellation));
        Assert.Equal(2, await read.ExamSessionSubmissions.CountAsync(Cancellation));
    }

    [Fact]
    public async Task Foreign_entries_and_an_unavailable_key_cannot_authorize_a_retry()
    {
        using var fixture = new ExamSessionFixture { FailInvitation = 1 };
        var first = await fixture.Handler().HandleAsync(Create(1), Cancellation);
        var other = await fixture.Handler().HandleAsync(Create(1), Cancellation);
        var retry = Retry(first, 0);
        await Error(ExamSessionSubmissionError.RetryUnavailable,
            () => fixture.Handler().HandleAsync(retry with { SessionId = other.SessionId }, Cancellation));
        await Error(ExamSessionSubmissionError.RetryUnavailable,
            () => fixture.Handler(new EphemeralDataProtectionProvider()).HandleAsync(retry, Cancellation));
        await using var read = fixture.CreateDbContext();
        Assert.False(await read.RefTests.AnyAsync(Cancellation));
        Assert.False(await read.Jobs.AnyAsync(Cancellation));
    }

    [Fact]
    public void Match_is_length_delimited_normalized_and_bound_to_the_entry()
    {
        var matcher = new ExamSessionRetryMatcher(new EphemeralDataProtectionProvider());
        var now = DateTime.UtcNow;
        var session = ExamSession.Create(Guid.NewGuid(), "Sitting", Guid.NewGuid(),
            new ExamSessionSettings(1, 15, ExamQuestionSelection.SharedRandom, [], ["q"], true, false, null), now);
        var first = session.AddEntry(session.CreationRequestId, Guid.NewGuid(), 1, now);
        var other = session.AddEntry(session.CreationRequestId, Guid.NewGuid(), 2, now);
        var participant = Participant with { FirstName = "  Té  ", LastName = "st" };
        var check = matcher.Protect(first, participant);
        first.RecordFailure(ExamEntryFailure.Build, check, new byte[32], now);
        other.RecordFailure(ExamEntryFailure.Build, check, new byte[32], now);
        session.ConfirmSubmission(session.CreationRequestId, ExamSessionOperation.Create, [first, other], now);

        Assert.True(matcher.Matches(first, participant with
        {
            FirstName = "Te\u0301", Email = Participant.Email.ToUpperInvariant()
        }, now));
        Assert.False(matcher.Matches(other, participant, now));
        Assert.False(matcher.Matches(first, participant with { FirstName = "Tés", LastName = "t" }, now));
        Assert.False(matcher.Matches(first, participant with { Email = "other@example.invalid" }, now));
        Assert.False(matcher.Matches(first, participant, now.AddDays(7)));
    }

    private static ServiceProvider KeyProvider(SqliteConnection connection)
    {
        var services = new ServiceCollection();
        services.AddDbContextFactory<RefTestManagementContext>(builder => builder.UseSqlite(connection));
        services.AddDataProtection().SetApplicationName("RefTestManagement")
            .PersistKeysToDbContext<RefTestManagementContext>();
        return services.BuildServiceProvider();
    }
}
