using Handball.Belgium.RefTestManagement.Domain.Events;
using Handball.Belgium.RefTestManagement.Domain.Security;

namespace Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;

/// <summary>Owned by exactly one group. Removing the row removes all reusable contact data.</summary>
public sealed class ParticipantGroupMember : IHasDomainEvents
{
    private ParticipantGroupMember() { }

    internal ParticipantGroupMember(Guid groupId, ParticipantContact contact, DateTime nowUtc)
    {
        Id = Guid.NewGuid();
        GroupId = groupId;
        Confirm(contact, nowUtc);
    }

    public Guid Id { get; private set; }
    public Guid GroupId { get; private set; }
    public long Version { get; private set; }
    public string FirstName { get; private set; } = null!;
    public string LastName { get; private set; } = null!;
    public string Email { get; private set; } = null!;
    private byte[] _emailLookupKey = null!;
    public byte[] EmailLookupKey => [.. _emailLookupKey];
    public DateTime ConfirmedAtUtc { get; private set; }
    public DateTime ExpiresAtUtc { get; private set; }
    public ParticipantContact Contact => ParticipantContact.Create(FirstName, LastName, Email);

    // All changes are recorded on the parent. Never let the interceptor serialize a property diff.
    public IReadOnlyList<IDomainEvent> DomainEvents => [];
    public void ClearDomainEvents() { }

    internal void Confirm(ParticipantContact contact, DateTime nowUtc)
    {
        Version = checked(Version + 1);
        FirstName = contact.FirstName;
        LastName = contact.LastName;
        Email = contact.Email;
        _emailLookupKey = TokenService.HashBytes(contact.MailboxKey);
        ConfirmedAtUtc = nowUtc;
        ExpiresAtUtc = nowUtc.AddMonths(12);
    }
}
