using Handball.Belgium.RefTestManagement.Domain.Events;
using Handball.Belgium.RefTestManagement.Domain.Security;
using static Handball.Belgium.RefTestManagement.Domain.ParticipantGroups.ParticipantGroupChange;

namespace Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;

/// <summary>A staff-managed roster source. Issued exams never retain a reference to it.</summary>
public sealed class ParticipantGroup : IHasDomainEvents
{
    private readonly List<IDomainEvent> _events = [];
    private readonly List<ParticipantGroupMember> _members = [];

    private ParticipantGroup() { }

    public Guid Id { get; private set; }
    public string Name { get; private set; } = null!;
    public string SearchName { get; private set; } = null!;
    public string NameKey { get; private set; } = null!;
    public long Version { get; private set; }
    public DateTime CreatedAtUtc { get; private set; }
    public DateTime UpdatedAtUtc { get; private set; }
    public DateTime? RetiredAtUtc { get; private set; }
    public IReadOnlyCollection<ParticipantGroupMember> Members => _members.AsReadOnly();
    public IReadOnlyList<IDomainEvent> DomainEvents => _events;
    public void ClearDomainEvents() => _events.Clear();

    public static ParticipantGroup Create(string name, DateTime nowUtc)
    {
        RequireUtc(nowUtc);
        var group = new ParticipantGroup { Id = Guid.NewGuid(), CreatedAtUtc = nowUtc };
        group.SetName(name);
        group.Record(Created, nowUtc, 0);
        return group;
    }

    public void Rename(long expected, string name, DateTime nowUtc)
    {
        Check(expected, nowUtc);
        var old = Name;
        SetName(name);
        if (Name != old) Record(Renamed, nowUtc, 0);
    }

    public void Retire(long expected, DateTime nowUtc)
    {
        Check(expected, nowUtc);
        Name = SearchName = string.Empty;
        NameKey = $"R:{Id:N}";
        RetiredAtUtc = nowUtc;
        Record(Retired, nowUtc, _members.Count);
        _members.Clear();
    }

    public ParticipantGroupMember Add(long expected, ParticipantContact contact, bool storageAuthorized,
        bool confirmDistinct, DateTime nowUtc)
    {
        Check(expected, nowUtc);
        RequireAuthorization(storageAuthorized);
        CheckOverlap(contact, null, confirmDistinct, nowUtc);
        var member = new ParticipantGroupMember(Id, contact, nowUtc);
        _members.Add(member);
        Record(Added, nowUtc);
        return member;
    }

    public void Correct(long expected, Guid memberId, long memberVersion, ParticipantContact contact,
        bool storageAuthorized, bool confirmDistinct, DateTime nowUtc)
    {
        var member = Current(expected, memberId, memberVersion, nowUtc);
        RequireAuthorization(storageAuthorized);
        if (member.Contact == contact) return;
        CheckOverlap(contact, member, confirmDistinct, nowUtc);
        member.Confirm(contact, nowUtc);
        Record(Corrected, nowUtc);
    }

    public void Renew(long expected, Guid memberId, long memberVersion, bool storageAuthorized, DateTime nowUtc)
    {
        var member = Current(expected, memberId, memberVersion, nowUtc);
        RequireAuthorization(storageAuthorized);
        member.Confirm(member.Contact, nowUtc);
        Record(Renewed, nowUtc);
    }

    public void Remove(long expected, Guid memberId, long memberVersion, DateTime nowUtc)
    {
        var member = Current(expected, memberId, memberVersion, nowUtc);
        _members.Remove(member);
        Record(Removed, nowUtc);
    }

    /// <summary>Privacy cleanup has no staff switch. Recheck the exact match, including unswept rows.</summary>
    public int Withdraw(string mailboxKey, DateTime nowUtc)
    {
        Check(Version, nowUtc);
        var count = _members.RemoveAll(m => m.Contact.MailboxKey == mailboxKey);
        if (count > 0) Record(Withdrawn, nowUtc, count);
        return count;
    }

    public bool Expire(Guid memberId, long memberVersion, DateTime nowUtc)
    {
        Check(Version, nowUtc);
        var count = _members.RemoveAll(m => m.Id == memberId && m.Version == memberVersion && m.ExpiresAtUtc <= nowUtc);
        if (count > 0) Record(Expired, nowUtc);
        return count > 0;
    }

    private ParticipantGroupMember Current(long expected, Guid id, long memberVersion, DateTime nowUtc)
    {
        Check(expected, nowUtc);
        return _members.SingleOrDefault(m => m.Id == id && m.Version == memberVersion && m.ExpiresAtUtc > nowUtc)
            ?? throw new ParticipantGroupException("GROUP_STALE");
    }

    private void CheckOverlap(ParticipantContact contact, ParticipantGroupMember? except, bool confirmDistinct, DateTime now)
    {
        var conflict = false;
        foreach (var member in _members.Where(m => m != except && m.ExpiresAtUtc > now))
        {
            var other = member.Contact;
            var mailbox = other.MailboxKey == contact.MailboxKey;
            var name = other.NameKey == contact.NameKey;
            if (mailbox && name) throw new ParticipantGroupException("GROUP_DUPLICATE");
            conflict |= mailbox || name;
        }
        if (conflict && !confirmDistinct) throw new ParticipantGroupException("GROUP_CONFIRM_DISTINCT");
    }

    private void SetName(string name)
    {
        var normalized = ParticipantContact.Text(name, 100).Normalize();
        if (normalized.Contains('@') || normalized.Length > 100)
            throw new ParticipantGroupException("GROUP_INVALID");
        Name = normalized;
        SearchName = normalized.ToUpperInvariant().Normalize();
        NameKey = "A:" + TokenService.Hash(SearchName);
    }

    private void Check(long expected, DateTime nowUtc)
    {
        RequireUtc(nowUtc);
        if (RetiredAtUtc.HasValue || Version != expected) throw new ParticipantGroupException("GROUP_STALE");
    }

    private static void RequireUtc(DateTime now)
    {
        if (now.Kind != DateTimeKind.Utc) throw new ParticipantGroupException("GROUP_INVALID");
    }

    private static void RequireAuthorization(bool confirmed)
    {
        if (!confirmed) throw new ParticipantGroupException("GROUP_STORAGE_REQUIRED");
    }

    private void Record(ParticipantGroupChange change, DateTime now, int count = 1)
    {
        Version = checked(Version + 1);
        UpdatedAtUtc = now;
        _events.Add(new ParticipantGroupEvent(Id, Version, change, count) { OccurredAt = now });
    }
}
