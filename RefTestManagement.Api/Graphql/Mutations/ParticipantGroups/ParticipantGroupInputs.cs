using System.Globalization;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.ParticipantGroups;

public sealed record CreateParticipantGroupInput(string Name)
{
    public override string ToString() => nameof(CreateParticipantGroupInput);
}

public sealed record RenameParticipantGroupInput(Guid GroupId, string ExpectedVersion, string Name)
{
    public override string ToString() => nameof(RenameParticipantGroupInput);
}

public sealed record RetireParticipantGroupInput(Guid GroupId, string ExpectedVersion)
{
    public override string ToString() => nameof(RetireParticipantGroupInput);
}

public sealed record AddParticipantGroupMemberInput(Guid GroupId, string ExpectedVersion,
    string FirstName, string LastName, string Email, bool StorageAuthorized, bool ConfirmDistinct)
{
    public override string ToString() => nameof(AddParticipantGroupMemberInput);
}

public sealed record CorrectParticipantGroupMemberInput(Guid GroupId, string ExpectedVersion,
    Guid MemberId, string ExpectedMemberVersion, string FirstName, string LastName, string Email,
    bool StorageAuthorized, bool ConfirmDistinct)
{
    public override string ToString() => nameof(CorrectParticipantGroupMemberInput);
}

public sealed record RemoveParticipantGroupMemberInput(Guid GroupId, string ExpectedVersion,
    Guid MemberId, string ExpectedMemberVersion)
{
    public override string ToString() => nameof(RemoveParticipantGroupMemberInput);
}

public sealed record RenewParticipantGroupMemberInput(Guid GroupId, string ExpectedVersion,
    Guid MemberId, string ExpectedMemberVersion, bool StorageAuthorized)
{
    public override string ToString() => nameof(RenewParticipantGroupMemberInput);
}

internal static class ParticipantGroupInput
{
    // Revisions travel as canonical strings so the browser never rounds a concurrency token.
    internal static long Revision(string value) =>
        long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) &&
        number > 0 && value == number.ToString(CultureInfo.InvariantCulture)
            ? number : throw new ParticipantGroupException("GROUP_INVALID");
}
