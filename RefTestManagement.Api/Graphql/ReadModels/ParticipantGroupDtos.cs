using System.Globalization;
using Handball.Belgium.RefTestManagement.Application.Abstractions;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;

public sealed record ParticipantGroupPage(IReadOnlyList<ParticipantGroupItem> Items, bool HasMore);

public sealed record ParticipantGroupItem(Guid Id, string Name, string Version, int Count)
{
    internal static ParticipantGroupItem From(GroupSummary group) =>
        new(group.Id, group.Name, group.Version.ToString(CultureInfo.InvariantCulture), group.Count);

    public override string ToString() => nameof(ParticipantGroupItem);
}

public sealed record ParticipantGroupMemberPage(IReadOnlyList<ParticipantGroupMemberItem> Items, bool HasMore);

public sealed record ParticipantGroupMemberItem(Guid Id, string Version, string FirstName, string LastName, string Email,
    DateTime ConfirmedAtUtc, DateTime ExpiresAtUtc)
{
    internal static ParticipantGroupMemberItem From(GroupMemberSummary member) =>
        new(member.Id, member.Version.ToString(CultureInfo.InvariantCulture), member.FirstName, member.LastName,
            member.Email, member.ConfirmedAtUtc, member.ExpiresAtUtc);

    public override string ToString() => nameof(ParticipantGroupMemberItem);
}
