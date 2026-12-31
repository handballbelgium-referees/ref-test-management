using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ExamSessionDomainTests
{
    private static readonly DateTime Now = new(2026, 12, 1, 10, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Settings_capture_the_original_draw_and_reject_contradictory_modes()
    {
        string[] numbers = ["2:1", "3:4"];
        string[] ids = ["id-a", "id-b"];
        var settings = new ExamSessionSettings(2, 20, ExamQuestionSelection.Fixed, numbers, ids, true, false, Now);
        ids[0] = "changed";
        numbers[0] = "changed";

        Assert.Equal("2:1", settings.SpecificQuestionNumbers[0]);
        Assert.Equal("id-a", settings.SharedQuestionIds[0]);
        Assert.Throws<ArgumentException>(() => new ExamSessionSettings(
            2, 20, ExamQuestionSelection.RandomPerParticipant, [], ids, false, false, null));
        Assert.Throws<ArgumentException>(() => new ExamSessionSettings(
            2, 20, ExamQuestionSelection.SharedRandom, [], ["one", "one"], false, false, null));
        Assert.Throws<ArgumentOutOfRangeException>(() => new ExamSessionSettings(
            201, 20, ExamQuestionSelection.RandomPerParticipant, [], [], false, false, null));
    }

    [Fact]
    public void Rescheduling_preserves_the_draw_and_freezes_the_defaults_on_first_start()
    {
        var settings = new ExamSessionSettings(1, 30, ExamQuestionSelection.Fixed,
            ["2:1"], ["q"], true, true, null);
        var session = ExamSession.Create(Guid.NewGuid(), "Sitting", Guid.NewGuid(), settings, Now);
        var opening = Now.AddDays(10);
        var schedule = new RefTestSchedule(InvitationMode.Scheduled, Now, opening, opening.AddDays(7), "UTC");
        session.ReplaceSchedule(schedule);
        var snapshot = session.Settings;
        session.ReplaceSchedule(schedule);
        Assert.Same(snapshot, session.Settings);
        Assert.Null(settings.Schedule);
        Assert.Equal(1L, snapshot.ScheduleRevision);
        Assert.Equal(opening, snapshot.ScheduledAt);
        Assert.Equal(["2:1"], snapshot.SpecificQuestionNumbers);
        Assert.Equal(["q"], snapshot.SharedQuestionIds);
        Assert.True(snapshot.SendAutomatedResults);
        Assert.Equal(30, snapshot.MaxTimeInMinutes);
        session.LockRoster(opening);
        var changed = new RefTestSchedule(InvitationMode.Disabled, null, opening, opening.AddHours(1), "UTC");
        Assert.Throws<InvalidOperationException>(() => session.ReplaceSchedule(changed));
        Assert.Same(snapshot, session.Settings);
    }

    [Fact]
    public void Confirmation_requires_a_result_for_each_entry_and_the_original_session()
    {
        var session = CreateSession();
        var entry = session.AddEntry(session.CreationRequestId, Guid.NewGuid(), 1, Now);
        Assert.Throws<ArgumentException>(() => Confirm(session, entry));
        entry.RecordFailure(ExamEntryFailure.Build, "check", new byte[32], Now);
        Assert.Throws<ArgumentException>(() => Confirm(CreateSession(), entry));
        var receipt = Confirm(session, entry);
        Assert.Equal(entry.RowKey, Assert.Single(receipt.Outcomes).RowKey);
        Assert.Throws<ArgumentException>(() => Confirm(session, entry));
        Assert.Equal("Sitting", session.Name);
        Assert.Throws<ArgumentOutOfRangeException>(() => ExamSession.Create(
            Guid.NewGuid(), new string('x', 257), session.TitleId, session.Settings, Now));
    }

    [Fact]
    public void An_unconfirmed_addition_cannot_bypass_the_roster_lock_as_a_retry()
    {
        var session = CreateSession();
        Confirm(session, FailedEntry(session));
        var requestId = Guid.NewGuid();
        var addition = session.AddEntry(requestId, Guid.NewGuid(), 1, Now.AddMinutes(1));
        addition.RecordFailure(ExamEntryFailure.Build, "check", new byte[32], Now.AddMinutes(1));
        session.LockRoster(Now.AddMinutes(2));

        Assert.False(addition.CanRetry(Now.AddMinutes(3)));
        Assert.Throws<InvalidOperationException>(() =>
            session.ConfirmSubmission(requestId, ExamSessionOperation.Add, [addition], Now.AddMinutes(3)));
        Assert.Throws<ArgumentException>(() =>
            session.ConfirmSubmission(Guid.NewGuid(), ExamSessionOperation.Retry, [addition], Now.AddMinutes(3)));
    }

    [Fact]
    public void First_start_blocks_additions_but_a_confirmed_failure_can_be_retried_once()
    {
        var session = CreateSession();
        var entry = FailedEntry(session);
        var original = Confirm(session, entry);
        session.LockRoster(Now.AddMinutes(1));
        session.LockRoster(Now.AddHours(1));

        Assert.Equal(Now.AddMinutes(1), session.RosterLockedAtUtc);
        Assert.Single(session.DomainEvents.OfType<ExamSessionRosterLockedEvent>());
        Assert.Throws<InvalidOperationException>(() => session.AddEntry(Guid.NewGuid(), Guid.NewGuid(), 2, Now));

        var attempt = CreateAttempt(session.TitleId);
        entry.LinkAttempt(attempt, Now.AddDays(1));
        var retry = session.ConfirmSubmission(Guid.NewGuid(), ExamSessionOperation.Retry, [entry], Now.AddDays(1));

        Assert.Equal(entry.Id, attempt.ExamSessionEntryId);
        Assert.Equal(ExamEntryFailure.Invitation, Assert.Single(original.Outcomes).Failure);
        Assert.Null(Assert.Single(retry.Outcomes).Failure);
        Assert.Null(entry.ProtectedMatch);
        Assert.Null(entry.EmailLookupKey);
        Assert.Null(entry.RetryExpiresAtUtc);
        Assert.Throws<InvalidOperationException>(() => entry.LinkAttempt(CreateAttempt(session.TitleId), Now.AddDays(2)));
    }

    [Fact]
    public void Cooldown_and_failure_never_renew_the_original_seven_day_deadline()
    {
        var session = CreateSession();
        var entry = FailedEntry(session);
        Confirm(session, entry);
        entry.RejectMatch(Now.AddMinutes(2), Now.AddMinutes(1));
        Assert.False(entry.CanRetry(Now.AddMinutes(1)));
        Assert.True(entry.CanRetry(Now.AddMinutes(2)));
        entry.RecordRetryFailure(ExamEntryFailure.Build, Now.AddDays(4));
        session.ConfirmSubmission(Guid.NewGuid(), ExamSessionOperation.Retry, [entry], Now.AddDays(4));

        var deadline = Now.AddDays(7);
        Assert.Equal(deadline, entry.RetryExpiresAtUtc);
        Assert.True(entry.CanRetry(deadline.AddTicks(-1)));
        Assert.False(entry.CanRetry(deadline));
        Assert.False(entry.ClearExpiredMatch(deadline.AddTicks(-1)));
        Assert.True(entry.ClearExpiredMatch(deadline));
        Assert.False(entry.ClearExpiredMatch(deadline));
        Assert.Null(entry.EmailLookupKey);
        Assert.Null(entry.ProtectedMatch);
        Assert.Null(entry.RetryBlockedUntilUtc);
        Assert.Equal(0, entry.RejectedMatchCount);
        Assert.Equal(ExamEntryFailure.Build, entry.Failure);
    }

    [Theory]
    [InlineData(ExamEntryDisposition.Withdrawn)]
    [InlineData(ExamEntryDisposition.Anonymized)]
    [InlineData(ExamEntryDisposition.Removed)]
    public void Exclusion_clears_the_check_and_keeps_withdrawal_distinct(ExamEntryDisposition disposition)
    {
        var session = CreateSession();
        var entry = FailedEntry(session);
        Confirm(session, entry);
        entry.Exclude(disposition, Now.AddMinutes(2));
        Assert.Equal(disposition, entry.Disposition);
        Assert.Null(entry.EmailLookupKey);
        Assert.Null(entry.ProtectedMatch);
        Assert.Throws<InvalidOperationException>(() => entry.LinkAttempt(CreateAttempt(session.TitleId), Now.AddDays(1)));
        entry.Exclude(ExamEntryDisposition.Removed, Now.AddDays(2));
        Assert.Equal(disposition == ExamEntryDisposition.Withdrawn ? disposition : ExamEntryDisposition.Removed,
            entry.Disposition);
    }

    private static ExamSession CreateSession() => ExamSession.Create(
        Guid.NewGuid(), "  Sitting  ", Guid.NewGuid(),
        new ExamSessionSettings(1, 20, ExamQuestionSelection.SharedRandom, [], ["q"], true, false, null), Now);

    private static ExamSessionEntry FailedEntry(ExamSession session)
    {
        var entry = session.AddEntry(session.CreationRequestId, Guid.NewGuid(), 1, Now);
        entry.RecordFailure(ExamEntryFailure.Invitation, "check", new byte[32], Now);
        return entry;
    }

    private static ExamSessionSubmission Confirm(ExamSession session, ExamSessionEntry entry) =>
        session.ConfirmSubmission(session.CreationRequestId, ExamSessionOperation.Create, [entry], Now);

    internal static RefTest CreateAttempt(Guid titleId) =>
        RefTest.Create(titleId, "Test", "Fixture", "fixture@example.invalid", 1, 20, ["q"], false, false, now: Now);
}
