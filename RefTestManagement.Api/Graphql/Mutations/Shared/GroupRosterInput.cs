using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;

/// <summary>Transient sources and reviewed exceptions for the first creation only.</summary>
public sealed record GroupRosterInput(List<GroupRosterBindingInput> Bindings,
    List<RosterResolutionInput>? Resolutions = null)
{
    internal GroupRosterSelection ToSelection()
    {
        // Bound the entire nested payload before copying. Each of the two conflict categories can
        // cover each row just once. An invalid selection must still pass through receipt recovery
        // and live authorization before the application can return any review details.
        if (Bindings.Count is < 1 or > RosterValidation.Limit)
            return new([]);
        var invalidResolutions = Resolutions is { } resolutions &&
            (resolutions.Count > RosterValidation.Limit ||
             resolutions.Any(item => item.Rows.Count is < 2 or > RosterValidation.Limit) ||
             resolutions.Sum(item => item.Rows.Count) > 2 * RosterValidation.Limit);

        try
        {
            return new([.. Bindings.Select(binding => binding.ToBinding())],
                invalidResolutions ? [new RosterResolution(string.Empty, [])] :
                    Resolutions?.Select(item => item.ToResolution()).ToArray());
        }
        catch (ParticipantGroupException ex) when (ex.Code == "GROUP_INVALID")
        {
            return new([]);
        }
    }

    public override string ToString() => nameof(GroupRosterInput);
}

/// <summary>Supply only inputIndex for standalone creation or rowKey for a session.</summary>
public sealed record GroupRosterBindingInput(Guid GroupId, string ExpectedVersion, Guid MemberId,
    string ExpectedMemberVersion, int? InputIndex = null, Guid? RowKey = null)
{
    internal GroupRosterBinding ToBinding() => new(new(InputIndex, RowKey),
        new(GroupId, ParticipantGroupInput.Revision(ExpectedVersion)),
        new(MemberId, ParticipantGroupInput.Revision(ExpectedMemberVersion)));

    public override string ToString() => nameof(GroupRosterBindingInput);
}

public sealed record RosterResolutionInput(string Code, List<ReviewedRosterRowInput> Rows)
{
    internal RosterResolution ToResolution() => new(Code, [.. Rows.Select(row => row.ToReviewedRow())]);
    public override string ToString() => nameof(RosterResolutionInput);
}

/// <summary>The exact contact reviewed for the submitted row, so corrections invalidate old decisions.</summary>
public sealed record ReviewedRosterRowInput(string FirstName, string LastName, string Email,
    int? InputIndex = null, Guid? RowKey = null)
{
    internal ReviewedRosterRow ToReviewedRow() => new(new(InputIndex, RowKey), new(FirstName, LastName, Email));
    public override string ToString() => nameof(ReviewedRosterRowInput);
}
