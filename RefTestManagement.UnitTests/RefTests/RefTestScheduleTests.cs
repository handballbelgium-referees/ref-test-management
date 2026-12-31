using System.ComponentModel.DataAnnotations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class RefTestScheduleTests
{
    private static readonly DateTime Now = new(2027, 2, 1, 8, 0, 0, DateTimeKind.Utc);
    private static readonly TimeSpan DefaultValidity = TimeSpan.FromDays(7);
    private static readonly DateTimeOffset Opening = new(2027, 2, 11, 9, 0, 0, TimeSpan.FromHours(1));
    private static readonly RefTestScheduleRequest Request = new(
        InvitationMode.Scheduled, "Europe/Brussels", Opening, Opening.AddDays(-10));

    [Fact]
    public void Early_invitation_leaves_seven_full_days_to_start_from_opening()
    {
        var schedule = RefTestSchedulePolicy.Resolve(Request, Now, DefaultValidity);

        Assert.Equal(InvitationMode.Scheduled, schedule.Mode);
        Assert.Equal(Now, schedule.InvitationAtUtc);
        Assert.Equal(Now.AddDays(10), schedule.OpensAtUtc);
        Assert.Equal(Now.AddDays(17), schedule.StartBeforeUtc);
        Assert.Equal("Europe/Brussels", schedule.TimeZoneId);
        Assert.Equal(7 * 86400L, schedule.ValiditySeconds);
    }

    [Theory]
    [InlineData(InvitationMode.Disabled)]
    [InlineData(InvitationMode.AsSoonAsEligible)]
    public void Opening_and_cutoff_are_independent_of_dispatch(InvitationMode mode)
    {
        var request = Request with { Mode = mode, InvitationAt = null, StartBefore = Opening.AddHours(2) };
        var schedule = RefTestSchedulePolicy.Resolve(request, Now, DefaultValidity);

        Assert.Null(schedule.InvitationAtUtc);
        Assert.Equal(Opening.UtcDateTime, schedule.OpensAtUtc);
        Assert.Equal(Opening.AddHours(2).UtcDateTime, schedule.StartBeforeUtc);
        Assert.Null(schedule.ValiditySeconds);
    }

    [Fact]
    public void Immediate_opening_uses_confirmation_time_and_the_supplied_default()
    {
        var request = new RefTestScheduleRequest(InvitationMode.AtOpening, "UTC");
        var schedule = RefTestSchedulePolicy.Resolve(request, Now.AddMilliseconds(500), TimeSpan.FromHours(3));

        Assert.Equal(Now, schedule.OpensAtUtc);
        Assert.Equal(Now, schedule.InvitationAtUtc);
        Assert.Equal(Now.AddHours(3), schedule.StartBeforeUtc);
        Assert.Equal(DateTimeKind.Utc, schedule.OpensAtUtc.Kind);
    }

    [Fact]
    public void Explicit_dispatch_may_equal_opening_but_cannot_be_later()
    {
        var schedule = RefTestSchedulePolicy.Resolve(Request with { InvitationAt = Opening }, Now, DefaultValidity);
        Assert.Equal(schedule.OpensAtUtc, schedule.InvitationAtUtc);
        Reject(Request with { InvitationAt = Opening.AddSeconds(1) });
    }

    [Fact]
    public void Invitation_mode_and_dispatch_instant_must_agree()
    {
        Reject(Request with { Mode = InvitationMode.Disabled });
        Reject(Request with { Mode = InvitationMode.AsSoonAsEligible });
        Reject(Request with { Mode = InvitationMode.AtOpening });
        Reject(Request with { Mode = (InvitationMode)999 });
        Reject(Request with { InvitationAt = null });
    }

    [Fact]
    public void Conflicting_or_empty_windows_and_unrepresentable_intervals_are_rejected()
    {
        Reject(Request with { StartBefore = Opening.AddHours(1), Validity = DefaultValidity });
        Reject(Request with { StartBefore = Opening });
        Reject(Request with { StartBefore = Opening.AddSeconds(-1) });
        Reject(Request with { Validity = TimeSpan.Zero });
        Reject(Request with { Validity = TimeSpan.FromSeconds(-1) });
        Reject(Request with { Validity = TimeSpan.FromMilliseconds(1500) });
        Reject(Request with { Validity = TimeSpan.FromDays(3650).Add(TimeSpan.FromSeconds(1)) });
        Reject(new RefTestScheduleRequest(InvitationMode.Disabled, "UTC",
            new DateTimeOffset(9999, 12, 31, 23, 59, 59, TimeSpan.Zero)));
    }

    [Fact]
    public void Startup_rejects_a_fractional_default_before_it_can_reach_confirmation()
    {
        var invalid = new RefTestExpirationConfiguration { ExpirationIfNotStarted = TimeSpan.FromMilliseconds(1500) };
        var errors = new List<ValidationResult>();
        Assert.False(Validator.TryValidateObject(invalid, new ValidationContext(invalid), errors, true));
        Assert.Contains(nameof(invalid.ExpirationIfNotStarted), Assert.Single(errors).MemberNames);
        Assert.Throws<RefTestValidationException>(() =>
            RefTestSchedulePolicy.Resolve(Request, Now, invalid.ExpirationIfNotStarted));
    }

    [Fact]
    public void The_configured_interval_must_also_be_valid_when_used_as_the_default()
    {
        Assert.Throws<RefTestValidationException>(() => RefTestSchedulePolicy.Resolve(Request, Now, TimeSpan.Zero));
        var shortest = RefTestSchedulePolicy.Resolve(Request, Now, TimeSpan.FromSeconds(1));
        var longest = RefTestSchedulePolicy.Resolve(Request, Now, TimeSpan.FromDays(3650));
        Assert.Equal(Opening.UtcDateTime.AddSeconds(1), shortest.StartBeforeUtc);
        Assert.Equal(Opening.UtcDateTime.AddDays(3650), longest.StartBeforeUtc);
    }

    [Fact]
    public void An_edit_can_keep_the_current_opening_but_cannot_backdate_or_leave_the_window_closed()
    {
        var current = Opening.UtcDateTime;
        var later = current.AddDays(3);
        var edit = Request with { StartBefore = Opening.AddDays(4) };
        var schedule = RefTestSchedulePolicy.Resolve(edit, later, DefaultValidity, current);
        Assert.Equal(current, schedule.OpensAtUtc);
        Assert.Equal(later.AddDays(1), schedule.StartBeforeUtc);

        Assert.Throws<RefTestValidationException>(() => RefTestSchedulePolicy.Resolve(edit, later, DefaultValidity));
        Assert.Throws<RefTestValidationException>(() => RefTestSchedulePolicy.Resolve(
            edit with { OpensAt = Opening.AddHours(1) }, later, DefaultValidity, current));
        Assert.Throws<RefTestValidationException>(() => RefTestSchedulePolicy.Resolve(
            edit with { StartBefore = Opening.AddDays(3) }, later, DefaultValidity, current));
        Assert.Throws<RefTestValidationException>(() => RefTestSchedulePolicy.Resolve(
            Request, later, DefaultValidity, current));
    }

    [Fact]
    public void Every_civil_time_needs_a_matching_zone_offset_and_whole_seconds()
    {
        Reject(Request with { TimeZoneId = "Invalid/Zone" });
        Reject(Request with { TimeZoneId = "Romance Standard Time" });
        Reject(Request with { OpensAt = Opening.ToUniversalTime() });
        Reject(Request with { InvitationAt = Opening.AddDays(-1).ToUniversalTime() });
        Reject(Request with { StartBefore = Opening.AddDays(1).ToUniversalTime() });
        Reject(Request with { OpensAt = Opening.AddTicks(1) });
    }

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void Neither_offset_makes_the_skipped_Brussels_hour_valid(int offsetHours)
    {
        var gap = new DateTimeOffset(2027, 3, 28, 2, 30, 0, TimeSpan.FromHours(offsetHours));
        Reject(Request with { OpensAt = gap });
    }

    [Theory]
    [InlineData(2, 0)]
    [InlineData(1, 1)]
    public void Repeated_Brussels_hour_uses_the_occurrence_selected_by_offset(int offsetHours, int utcHour)
    {
        var local = new DateTimeOffset(2027, 10, 31, 2, 30, 0, TimeSpan.FromHours(offsetHours));
        var schedule = RefTestSchedulePolicy.Resolve(Request with { OpensAt = local }, Now, DefaultValidity);
        Assert.Equal(new DateTime(2027, 10, 31, utcHour, 30, 0, DateTimeKind.Utc), schedule.OpensAtUtc);
    }

    [Theory]
    [InlineData(3, 25, 1, 2, 167)]
    [InlineData(10, 28, 2, 1, 169)]
    public void A_week_is_168_elapsed_hours_while_fixed_cutoffs_keep_their_own_offsets(
        int month, int day, int openingOffset, int cutoffOffset, int fixedHours)
    {
        var start = new DateTimeOffset(2027, month, day, 9, 0, 0, TimeSpan.FromHours(openingOffset));
        var end = new DateTimeOffset(start.DateTime.AddDays(7), TimeSpan.FromHours(cutoffOffset));
        var relative = RefTestSchedulePolicy.Resolve(
            Request with { OpensAt = start, Validity = DefaultValidity }, Now, TimeSpan.FromDays(1));
        var absolute = RefTestSchedulePolicy.Resolve(
            Request with { OpensAt = start, StartBefore = end }, Now, DefaultValidity);

        Assert.Equal(TimeSpan.FromHours(168), relative.StartBeforeUtc - relative.OpensAtUtc);
        Assert.Equal(TimeSpan.FromHours(fixedHours), absolute.StartBeforeUtc - absolute.OpensAtUtc);
        Assert.Equal(end.UtcDateTime, absolute.StartBeforeUtc);
    }

    private static void Reject(RefTestScheduleRequest request) =>
        Assert.Throws<RefTestValidationException>(() => RefTestSchedulePolicy.Resolve(request, Now, DefaultValidity));
}
