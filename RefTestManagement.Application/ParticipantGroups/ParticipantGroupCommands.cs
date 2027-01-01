using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;

namespace Handball.Belgium.RefTestManagement.Application.ParticipantGroups;

public readonly record struct GroupRevision(Guid Id, long Version);
public readonly record struct MemberRevision(Guid Id, long Version);
public sealed record ParticipantGroupCommand(GroupRevision Group, ParticipantGroupChange Change,
    string? Name = null, MemberRevision? Member = null, ParticipantContact? Contact = null,
    bool StorageAuthorized = false, bool ConfirmDistinct = false)
{
    public override string ToString() => nameof(ParticipantGroupCommand);
}
