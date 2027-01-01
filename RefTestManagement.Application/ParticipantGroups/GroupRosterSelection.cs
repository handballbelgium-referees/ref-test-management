using System.Collections.Immutable;
using Handball.Belgium.RefTestManagement.Application.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.ParticipantGroups;

/// <summary>One reviewed membership attached to a destination row, even after a local contact correction.</summary>
public readonly record struct GroupRosterBinding(RosterRowReference Row, GroupRevision Group, MemberRevision Member)
{
    public override string ToString() => nameof(GroupRosterBinding);
}

/// <summary>Transient input to the first creation only. Never copy bindings into an exam, receipt or job.</summary>
public sealed class GroupRosterSelection(IReadOnlyList<GroupRosterBinding> bindings,
    IReadOnlyList<RosterResolution>? resolutions = null)
{
    public const string InvalidBinding = "ROSTER_INVALID_BINDING";
    public const string RepeatedSource = "ROSTER_REPEATED_SOURCE";

    public ImmutableArray<GroupRosterBinding> Bindings { get; } = [.. bindings];
    public ImmutableArray<RosterResolution> Resolutions { get; } = resolutions is null ? [] : [.. resolutions];

    /// <summary>
    /// Review every participant, including manual rows. This checks references only.
    /// Admission must separately verify active memberships, access, expiry and revisions against the store.
    /// </summary>
    public ImmutableArray<RosterProblem> Review(IReadOnlyList<RefTestParticipant> participants,
        IReadOnlyList<Guid>? rowKeys = null, int capacity = RosterValidation.Limit)
    {
        var roster = RosterValidation.Review(participants, rowKeys, Resolutions, capacity);
        if (roster.Any(problem => problem.Code is RosterValidation.Capacity or RosterValidation.InvalidKey))
            return roster;

        // The chooser's per-preview group limit does not constrain a roster built over several imports.
        if (Bindings.Length is < 1 or > RosterValidation.Limit)
            return [.. roster, new(InvalidBinding, [])];

        var problems = new List<RosterProblem>();
        var bound = new HashSet<int>();
        var sources = new Dictionary<(Guid Group, Guid Member), int>();
        var versions = new Dictionary<Guid, long>();
        foreach (var binding in Bindings)
        {
            var position = binding.Row.Position(participants.Count, rowKeys);
            if (position < 0)
            {
                problems.Add(new(InvalidBinding, []));
                continue;
            }

            var (group, version) = binding.Group;
            var (member, memberVersion) = binding.Member;
            if (group == Guid.Empty || member == Guid.Empty || version <= 0 || memberVersion <= 0 ||
                !bound.Add(position) || (versions.TryGetValue(group, out var previous) && previous != version))
            {
                problems.Add(new(InvalidBinding, [position]));
                continue;
            }

            versions[group] = version;
            if (!sources.TryAdd((group, member), position))
            {
                var first = sources[(group, member)];
                problems.Add(new(RepeatedSource, [Math.Min(first, position), Math.Max(first, position)]));
            }
        }
        return [.. roster, .. problems];
    }
}
