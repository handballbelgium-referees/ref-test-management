using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;

namespace Handball.Belgium.RefTestManagement.Application.Abstractions;

public sealed record GroupSummary(Guid Id, string Name, long Version, int Count);
public sealed record GroupPage(IReadOnlyList<GroupSummary> Items, bool HasMore);
public sealed record GroupMemberSummary(Guid Id, long Version, string FirstName, string LastName, string Email,
    DateTime ConfirmedAtUtc, DateTime ExpiresAtUtc)
{
    public override string ToString() => nameof(GroupMemberSummary);
}

public sealed record GroupMemberPage(IReadOnlyList<GroupMemberSummary> Items, bool HasMore);

/// <summary>One isolated unit of work per authorized group operation.</summary>
public interface IParticipantGroupStore
{
    Task<GroupPage> ListAsync(string? search, int offset, int limit, CancellationToken ct);
    Task<GroupMemberPage> MembersAsync(GroupRevision group, int offset, int limit, CancellationToken ct);
    Task<ParticipantGroup> CreateAsync(string name, CancellationToken ct);
    Task<ParticipantGroup> ChangeAsync(ParticipantGroupCommand command, CancellationToken ct);
}
