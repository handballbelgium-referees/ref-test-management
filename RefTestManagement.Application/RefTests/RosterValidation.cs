using System.Collections.Immutable;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;

namespace Handball.Belgium.RefTestManagement.Application.RefTests;

/// <summary>Standalone rows use their original zero-based ordinal. Session rows use their existing request key.</summary>
public readonly record struct RosterRowReference(int? InputIndex = null, Guid? RowKey = null)
{
    internal int Position(int count, IReadOnlyList<Guid>? rowKeys)
    {
        if (rowKeys is null)
            return RowKey is null && InputIndex is int index && index >= 0 && index < count ? index : -1;

        if (rowKeys.Count != count || InputIndex is not null || RowKey is not Guid key || key == Guid.Empty)
            return -1;
        for (var i = 0; i < rowKeys.Count; i++)
            if (rowKeys[i] == key) return i;
        return -1;
    }
}

/// <summary>Transient reviewed values. Never expose the contacts in a diagnostic or a validation result.</summary>
public sealed class ReviewedRosterRow(RosterRowReference reference, RefTestParticipant participant)
{
    public RosterRowReference Reference { get; } = reference;
    public RefTestParticipant Participant { get; } = participant;
}

/// <summary>Keep these distinct people together for exactly one conflict category.</summary>
public sealed class RosterResolution(string code, IReadOnlyList<ReviewedRosterRow> rows)
{
    public string Code { get; } = code;
    public ImmutableArray<ReviewedRosterRow> Rows { get; } = [.. rows];
}

/// <summary>Only fixed codes and submitted row positions may cross the validation boundary.</summary>
public sealed record RosterProblem(string Code, ImmutableArray<int> Positions);

/// <summary>Compare the complete proposed roster, independently of how the rows were collected.</summary>
public static class RosterValidation
{
    public const int Limit = 200;
    public const string Capacity = "ROSTER_CAPACITY";
    public const string InvalidKey = "ROSTER_INVALID_KEY";
    public const string InvalidContact = "ROSTER_INVALID_CONTACT";
    public const string Duplicate = "ROSTER_DUPLICATE";
    public const string SharedMailbox = "ROSTER_SHARED_MAILBOX";
    public const string Namesake = "ROSTER_NAMESAKE";
    public const string InvalidResolution = "ROSTER_INVALID_RESOLUTION";

    /// <summary>Review the accepted rows only. Skips and pristine placeholders have already been removed.</summary>
    public static ImmutableArray<RosterProblem> Review(IReadOnlyList<RefTestParticipant> participants,
        IReadOnlyList<Guid>? rowKeys = null, IReadOnlyList<RosterResolution>? resolutions = null, int capacity = Limit)
    {
        if (capacity is < 1 or > Limit || participants.Count < 1 || participants.Count > capacity)
            return [new(Capacity, [])];
        if (rowKeys is not null && rowKeys.Count != participants.Count)
            return [new(InvalidKey, [])];

        var problems = new List<RosterProblem>();
        if (rowKeys is not null)
        {
            foreach (var group in Enumerable.Range(0, rowKeys.Count).GroupBy(i => rowKeys[i]))
                if (group.Key == Guid.Empty || group.Count() > 1)
                    problems.Add(new(InvalidKey, [.. group]));
            if (problems.Count != 0) return [.. problems];
        }

        var contacts = new Dictionary<int, ParticipantContact>();
        for (var i = 0; i < participants.Count; i++)
        {
            var contact = Contact(participants[i]);
            if (contact is null) problems.Add(new(InvalidContact, [i]));
            else contacts.Add(i, contact);
        }

        foreach (var group in contacts.GroupBy(row => (row.Value.NameKey, row.Value.MailboxKey)))
            if (group.Count() > 1) problems.Add(new(Duplicate, [.. group.Select(row => row.Key)]));

        // A person can be in a shared-mailbox set and a namesake set at the same time.
        // Each set requires its own decision. Exact repeats can never be acknowledged.
        var conflicts = new List<RosterProblem>();
        foreach (var group in contacts.GroupBy(row => row.Value.MailboxKey))
            if (group.Select(row => row.Value.NameKey).Distinct().Skip(1).Any())
                conflicts.Add(new(SharedMailbox, [.. group.Select(row => row.Key)]));
        foreach (var group in contacts.GroupBy(row => row.Value.NameKey))
            if (group.Select(row => row.Value.MailboxKey).Distinct().Skip(1).Any())
                conflicts.Add(new(Namesake, [.. group.Select(row => row.Key)]));

        if (resolutions is not null)
        {
            if (resolutions.Count > conflicts.Count)
                problems.Add(new(InvalidResolution, []));
            else
                foreach (var resolution in resolutions)
                    if (!Resolve(resolution, participants.Count, rowKeys, contacts, conflicts))
                        problems.Add(new(InvalidResolution, []));
        }
        return [.. problems, .. conflicts];
    }

    /// <summary>Only consume resolutions after successful roster review and source revalidation.</summary>
    public static IReadOnlySet<string> ConfirmedMailboxes(IEnumerable<RosterResolution> resolutions) =>
        resolutions.Where(r => r.Code == SharedMailbox)
            .Select(r => Contact(r.Rows[0].Participant)!.MailboxKey).ToHashSet(StringComparer.Ordinal);

    private static bool Resolve(RosterResolution? resolution, int count, IReadOnlyList<Guid>? rowKeys,
        Dictionary<int, ParticipantContact> contacts, List<RosterProblem> conflicts)
    {
        if (resolution is null || resolution.Rows.Length < 2 || resolution.Rows.Length > count) return false;
        var positions = new HashSet<int>();
        foreach (var row in resolution.Rows)
        {
            if (row is null) return false;
            var position = row.Reference.Position(count, rowKeys);
            if (!positions.Add(position) || !contacts.TryGetValue(position, out var current)) return false;
            var reviewed = Contact(row.Participant);
            if (reviewed is null || current.NameKey != reviewed.NameKey || current.MailboxKey != reviewed.MailboxKey)
                return false;
        }

        var match = conflicts.FindIndex(problem =>
            problem.Code == resolution.Code && positions.SetEquals(problem.Positions));
        if (match < 0) return false;
        conflicts.RemoveAt(match);
        return true;
    }

    internal static ParticipantContact? Contact(RefTestParticipant? row)
    {
        if (row is null) return null;
        try
        {
            return ParticipantContact.Create(row.FirstName, row.LastName, row.Email);
        }
        catch (ParticipantGroupException error) when (error.Code == "GROUP_INVALID")
        {
            return null;
        }
    }
}
