using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;

namespace Handball.Belgium.RefTestManagement.Application.ParticipantGroups;

/// <summary>Bounds are enforced before accessing the shared library, including the lookahead row.</summary>
public readonly record struct ParticipantGroupPageRequest(int Offset, int Limit)
{
    public void Validate()
    {
        if (Offset is < 0 or > int.MaxValue - 50 || Limit is < 1 or > 50)
            throw new ParticipantGroupException("GROUP_INVALID");
    }
}
