using Handball.Belgium.RefTestManagement.Domain.Events;

namespace Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;

public enum ParticipantGroupChange { Created, Renamed, Retired, Added, Corrected, Renewed, Removed, Withdrawn, Expired }

/// <summary>Keep the audit stream on the group. No member identifiers or free text.</summary>
public sealed record ParticipantGroupEvent(Guid GroupId, long Revision, ParticipantGroupChange Change, int Count)
    : DomainEventBase
{
    public override string ActionName => $"ParticipantGroup{Change}";
    public override object GetChanges() => new { GroupId, Revision, Reason = Change.ToString(), Count };
}
