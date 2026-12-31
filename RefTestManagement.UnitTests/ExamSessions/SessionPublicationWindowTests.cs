using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class SessionPublicationWindowTests
{
    private static readonly DateTime Deadline = new(2031, 2, 1, 13, 0, 0, DateTimeKind.Utc);

    [Fact]
    public void Empty_sitting_and_earlier_individual_deadlines_still_wait_for_the_session_deadline()
    {
        var empty = SessionPublicationWindow.Calculate(Deadline, []);
        var earlier = SessionPublicationWindow.Calculate(Deadline,
            [new(Deadline.AddHours(-1), RefTestStatus.Completed)]);

        foreach (var window in new[] { empty, earlier })
        {
            Assert.Equal(Deadline, window.LatestStartBeforeUtc);
            Assert.False(window.CanCloseAt(Deadline.AddTicks(-1)));
            Assert.True(window.CanCloseAt(Deadline));
            Assert.True(window.CanCloseAt(Deadline.AddTicks(1)));
        }
    }

    [Theory]
    [InlineData(RefTestStatus.Pending)]
    [InlineData(RefTestStatus.PendingApproval)]
    [InlineData(RefTestStatus.Rejected)]
    [InlineData(RefTestStatus.Completed)]
    [InlineData(RefTestStatus.Expired)]
    public void Latest_effective_deadline_controls_close_without_waiting_for_an_expiration_sweep(RefTestStatus status)
    {
        var latest = Deadline.AddMinutes(15);
        var window = SessionPublicationWindow.Calculate(Deadline,
            [new(latest, status), new(Deadline.AddMinutes(5), RefTestStatus.Completed)]);

        Assert.Equal(latest, window.LatestStartBeforeUtc);
        Assert.False(window.CanCloseAt(latest.AddTicks(-1)));
        Assert.True(window.CanCloseAt(latest));
    }

    [Fact]
    public void Running_attempt_beyond_page_one_blocks_close_through_extension_grace_and_delayed_completion()
    {
        var clock = new FakeClock(Deadline.AddMinutes(15));
        var roster = Enumerable.Repeat(new SessionPublicationAttempt(Deadline, RefTestStatus.Completed), 101)
            .Append(new(Deadline.AddMinutes(15), RefTestStatus.InProgress)).ToArray();
        var window = SessionPublicationWindow.Calculate(Deadline, roster);

        Assert.True(window.HasRunningAttempts);
        Assert.False(window.CanCloseAt(clock.GetUtcNow().UtcDateTime));
        // Start at 13:12, 30 minutes plus 10 approved extra minutes, then 60 seconds of grace.
        clock.Advance(TimeSpan.FromMinutes(37));
        Assert.False(window.CanCloseAt(clock.GetUtcNow().UtcDateTime));
        clock.Advance(TimeSpan.FromSeconds(60));
        Assert.False(window.CanCloseAt(clock.GetUtcNow().UtcDateTime));
        clock.Advance(TimeSpan.FromHours(1));
        Assert.False(window.CanCloseAt(clock.GetUtcNow().UtcDateTime));

        roster[^1] = roster[^1] with { Status = RefTestStatus.Completed };
        var committed = SessionPublicationWindow.Calculate(Deadline, roster);
        Assert.False(committed.HasRunningAttempts);
        Assert.True(committed.CanCloseAt(clock.GetUtcNow().UtcDateTime));
    }

    [Theory]
    [InlineData(ExamEntryDisposition.Withdrawn, false)]
    [InlineData(ExamEntryDisposition.Anonymized, false)]
    [InlineData(ExamEntryDisposition.Removed, false)]
    [InlineData(ExamEntryDisposition.Active, true)]
    public void Excluded_attempts_neither_extend_the_deadline_nor_block_close(
        ExamEntryDisposition disposition, bool anonymized)
    {
        var window = SessionPublicationWindow.Calculate(Deadline,
            [new(Deadline.AddDays(1), RefTestStatus.InProgress, disposition, anonymized)]);

        Assert.Equal(Deadline, window.LatestStartBeforeUtc);
        Assert.True(window.CanCloseAt(Deadline));
    }

    [Fact]
    public void Recalculation_uses_current_deadlines_in_both_directions()
    {
        var now = Deadline.AddMinutes(1);
        var attempt = new SessionPublicationAttempt(Deadline, RefTestStatus.Pending);
        Assert.True(SessionPublicationWindow.Calculate(Deadline, [attempt]).CanCloseAt(now));
        attempt = attempt with { StartBeforeUtc = Deadline.AddDays(1) };
        Assert.False(SessionPublicationWindow.Calculate(Deadline, [attempt]).CanCloseAt(now));
        attempt = attempt with { StartBeforeUtc = now };
        Assert.True(SessionPublicationWindow.Calculate(Deadline, [attempt]).CanCloseAt(now));
    }

    [Fact]
    public void Missing_or_ambiguous_instants_and_unknown_roster_states_cannot_authorize_close()
    {
        var ambiguous = DateTime.SpecifyKind(Deadline, DateTimeKind.Unspecified);
        Assert.Throws<RefTestValidationException>(() => SessionPublicationWindow.Calculate(default, []));
        Assert.Throws<RefTestValidationException>(() => SessionPublicationWindow.Calculate(Deadline,
            [new(ambiguous, RefTestStatus.Pending)]));
        Assert.Throws<RefTestValidationException>(() => SessionPublicationWindow.Calculate(Deadline,
            [new(Deadline, (RefTestStatus)999)]));
        Assert.Throws<RefTestValidationException>(() => SessionPublicationWindow.Calculate(Deadline,
            [new(Deadline, RefTestStatus.InProgress, (ExamEntryDisposition)999)]));
        var window = SessionPublicationWindow.Calculate(Deadline, []);
        Assert.Throws<RefTestValidationException>(() => window.CanCloseAt(ambiguous));
    }

    private sealed class FakeClock(DateTime now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(now);
        public void Advance(TimeSpan by) => now = now.Add(by);
    }
}
