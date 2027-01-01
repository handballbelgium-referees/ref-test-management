using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;

namespace Handball.Belgium.RefTestManagement.Application.ParticipantGroups;

/// <summary>Authorize the declared purpose again after I/O, before returning any names, counts or contacts.</summary>
public sealed class ParticipantGroupService(IParticipantGroupStore store, FeatureAccess features, TimeProvider time)
{
    public async Task<GroupPage> ListAsync(ParticipantGroupPurpose purpose, string? search, ParticipantGroupPageRequest page,
        Func<CancellationToken, Task<ParticipantGroupAccess>> authorize, CancellationToken ct)
    {
        page.Validate();
        if (search?.Length > 100 || search?.Any(char.IsControl) == true)
            throw new ParticipantGroupException("GROUP_INVALID");
        await CheckAsync(purpose, authorize, ct);
        var result = await store.ListAsync(search, page.Offset, page.Limit, ct);
        await CheckAsync(purpose, authorize, ct);
        return result;
    }

    public async Task<GroupMemberPage> MembersAsync(ParticipantGroupPurpose purpose, GroupRevision group,
        ParticipantGroupPageRequest page, Func<CancellationToken, Task<ParticipantGroupAccess>> authorize, CancellationToken ct)
    {
        page.Validate();
        Validate(group);
        await CheckAsync(purpose, authorize, ct);
        var result = await store.MembersAsync(group, page.Offset, page.Limit, ct);
        await CheckAsync(purpose, authorize, ct);
        var now = time.GetUtcNow().UtcDateTime;
        if (result.Items.Any(m => m.ExpiresAtUtc <= now))
            throw new ParticipantGroupException("GROUP_STALE");
        return result;
    }

    public async Task<GroupRevision> CreateAsync(string name,
        Func<CancellationToken, Task<ParticipantGroupAccess>> authorize, CancellationToken ct)
    {
        await CheckAsync(ParticipantGroupPurpose.Maintenance, authorize, ct);
        var result = await store.CreateAsync(name, ct);
        return new(result.Id, result.Version);
    }

    public async Task<GroupRevision> ChangeAsync(ParticipantGroupCommand command,
        Func<CancellationToken, Task<ParticipantGroupAccess>> authorize, CancellationToken ct)
    {
        Validate(command.Group);
        if (command.Member is { } member && (member.Id == Guid.Empty || member.Version < 1))
            throw new ParticipantGroupException("GROUP_INVALID");
        await CheckAsync(ParticipantGroupPurpose.Maintenance, authorize, ct);
        var result = await store.ChangeAsync(command, ct);
        return new(result.Id, result.Version);
    }

    private async Task CheckAsync(ParticipantGroupPurpose purpose,
        Func<CancellationToken, Task<ParticipantGroupAccess>> authorize, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var snapshot = await features.ReadAsync(ct);
        var access = await authorize(ct);
        ct.ThrowIfCancellationRequested();
        access.Require(purpose, snapshot.Values.Features);
    }

    private static void Validate(GroupRevision group)
    {
        if (group.Id == Guid.Empty || group.Version < 1)
            throw new ParticipantGroupException("GROUP_INVALID");
    }
}
