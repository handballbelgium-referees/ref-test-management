using System.Text.Json;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ParticipantGroupDomainTests
{
    private static readonly DateTime Now = new(2028, 2, 29, 12, 0, 0, DateTimeKind.Utc);
    private static readonly ParticipantContact Sample = ParticipantContact.Create("  Zoë ", "D'Art  Van", "part@example.invalid");

    [Fact]
    public void MembershipNeedsAffirmativeStorageConfirmationAndExpiresAtTheCalendarBoundary()
    {
        var group = ParticipantGroup.Create(" Club ", Now);
        Assert.Equal("Club", group.Name);
        Assert.Equal("GROUP_STORAGE_REQUIRED", Assert.Throws<ParticipantGroupException>(() =>
            group.Add(1, Sample, false, false, Now)).Code);
        var member = group.Add(1, Sample, true, false, Now);
        var expiry = new DateTime(2029, 2, 28, 12, 0, 0, DateTimeKind.Utc);
        Assert.Equal(expiry, member.ExpiresAtUtc);
        Assert.Equal(32, member.EmailLookupKey.Length);
        var lookup = member.EmailLookupKey;
        lookup[0] ^= 1;
        Assert.NotEqual(lookup[0], member.EmailLookupKey[0]);
        Assert.Equal("D'Art  Van", member.LastName);
        group.Rename(2, " Club ", Now.AddDays(1));
        group.Correct(2, member.Id, 1, Sample, true, false, Now.AddDays(1));
        Assert.Equal(2, group.Version);
        Assert.Equal(2, group.DomainEvents.Count);
        group.Rename(2, "Division", Now.AddDays(2));
        Assert.Equal(expiry, member.ExpiresAtUtc);
        Assert.Throws<ParticipantGroupException>(() => group.Renew(3, member.Id, 1, false, Now));
        Assert.Throws<ParticipantGroupException>(() => group.Correct(3, member.Id, 1, Sample, false, false, Now));
        Assert.Throws<ParticipantGroupException>(() => group.Renew(3, member.Id, 1, true, expiry));
        Assert.False(group.Expire(member.Id, 1, expiry.AddTicks(-1)));
        group.Renew(3, member.Id, 1, true, expiry.AddTicks(-1));
        Assert.False(group.Expire(member.Id, 1, expiry));
        Assert.Equal(2, member.Version);
        Assert.Equal(expiry.AddTicks(-1).AddMonths(12), member.ExpiresAtUtc);
        Assert.True(group.Expire(member.Id, 2, member.ExpiresAtUtc));
        Assert.Empty(group.Members);
    }

    [Fact]
    public void CorrectionsAreLocalAndStaleOrRetiredGroupsCannotBeChanged()
    {
        var first = ParticipantGroup.Create("First", Now);
        var second = ParticipantGroup.Create("Second", Now);
        var a = first.Add(1, Sample, true, false, Now);
        var b = second.Add(1, Sample, true, false, Now);
        Assert.NotEqual(a.Id, b.Id);
        Assert.Throws<ParticipantGroupException>(() => first.Remove(1, a.Id, 1, Now));
        Assert.Throws<ParticipantGroupException>(() => first.Remove(2, b.Id, 1, Now));
        var corrected = ParticipantContact.Create("Test", "Other", "next@example.invalid");
        first.Correct(2, a.Id, 1, corrected, true, false, Now.AddDays(1));
        Assert.Equal(corrected, a.Contact);
        Assert.Equal(Now.AddDays(1).AddMonths(12), a.ExpiresAtUtc);
        Assert.Equal(Sample, b.Contact);
        Assert.Throws<ParticipantGroupException>(() => first.Remove(3, a.Id, 1, Now));
        first.Remove(3, a.Id, 2, Now.AddDays(1));
        Assert.Empty(first.Members);
        second.Retire(2, Now);
        Assert.Empty(second.Members);
        Assert.Empty(second.Name);
        Assert.Empty(second.SearchName);
        Assert.Throws<ParticipantGroupException>(() => second.Add(3, Sample, true, false, Now));
        Assert.Throws<ParticipantGroupException>(() => second.Rename(3, "Restored", Now));
    }

    [Fact]
    public void SharedAddressesRequireReviewAndWithdrawalCoversEveryCopyWithoutDisclosingDetails()
    {
        var group = ParticipantGroup.Create("PrivateLabel", Now);
        var member = group.Add(1, Sample, true, false, Now);
        var duplicate = ParticipantContact.Create("Zoe\u0308", "d'art van", "PART@example.invalid");
        Assert.Equal("GROUP_DUPLICATE", Assert.Throws<ParticipantGroupException>(() =>
            group.Add(2, duplicate, true, true, Now)).Code);
        var other = ParticipantContact.Create("Second", "Contact", "PART@example.invalid");
        Assert.Equal("GROUP_CONFIRM_DISTINCT", Assert.Throws<ParticipantGroupException>(() =>
            group.Add(2, other, true, false, Now)).Code);
        group.Add(2, other, true, true, Now);
        Assert.Equal(0, group.Withdraw("UNRELATED", Now));
        Assert.Equal(2, group.Withdraw(Sample.MailboxKey, Now));
        Assert.Empty(group.Members);
        Assert.Empty(member.DomainEvents);
        Assert.Equal(4, group.DomainEvents.Count);
        foreach (var e in group.DomainEvents)
        {
            var json = JsonSerializer.Serialize(e.GetChanges());
            Assert.DoesNotContain("PrivateLabel", json);
            Assert.DoesNotContain("example", json);
            Assert.DoesNotContain("Contact", json);
            Assert.DoesNotContain(member.Id.ToString(), json);
        }
    }

    [Fact]
    public void RejectsInvalidTextAndInvalidClock()
    {
        foreach (var value in new[] { "", " ", "line\n", new string('a', 257) })
            Assert.Throws<ParticipantGroupException>(() => ParticipantContact.Create(value, "T", Sample.Email));
        foreach (var email in new[] { "@invalid", "a@b@c", "a b@c", "a@" })
            Assert.Throws<ParticipantGroupException>(() => ParticipantContact.Create("Test", "Row", email));
        Assert.Throws<ParticipantGroupException>(() => ParticipantGroup.Create(new string('t', 101), Now));
        Assert.Throws<ParticipantGroupException>(() => ParticipantGroup.Create("Club", DateTime.SpecifyKind(Now, DateTimeKind.Local)));
    }
}
