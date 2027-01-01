using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using static Handball.Belgium.RefTestManagement.Application.RefTests.RosterValidation;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class RosterValidationTests
{
    private static readonly RefTestParticipant First = new("Tést One", "O'Fixture de Test", "shared@example.invalid");
    private static readonly RefTestParticipant Second = First with { FirstName = "Test Two" };
    private static readonly RefTestParticipant Third = First with { Email = "other@example.invalid" };

    [Fact]
    public void NormalizedRepeatsCannotBeKeptEvenByExplicitAgreement()
    {
        var repeat = new RefTestParticipant("  TE\u0301ST   ONE ", " o'fixture  DE Test  ", " SHARED@EXAMPLE.INVALID ");
        var rows = new[] { First, Second, repeat };
        var result = Review(rows, resolutions: [Keep(SharedMailbox, rows, 0, 1, 2)]);
        AssertProblem(result, Duplicate, 0, 2);
        Assert.Single(result);
        Assert.Equal("  TE\u0301ST   ONE ", repeat.FirstName);

        var forged = Review(rows, resolutions: [Keep(Duplicate, rows, 0, 2)]);
        AssertProblem(forged, Duplicate, 0, 2);
        Assert.Contains(forged, problem => problem.Code == InvalidResolution);
        Assert.DoesNotContain("example.invalid", JsonSerializer.Serialize(forged));
        Assert.DoesNotContain("Fixture", JsonSerializer.Serialize(forged));
    }

    [Fact]
    public void OverlappingConflictsRequireSeparateDecisionsForTheEntireSet()
    {
        var rows = new[] { First, Second, Third, First with { FirstName = "Test Three" } };
        var initial = Review(rows);
        AssertProblem(initial, SharedMailbox, 0, 1, 3);
        AssertProblem(initial, Namesake, 0, 2);
        var shared = Keep(SharedMailbox, rows, 3, 0, 1);
        var names = Keep(Namesake, rows, 0, 2);
        AssertProblem(Review(rows, resolutions: [shared]), Namesake, 0, 2);
        Assert.Empty(Review(rows, resolutions: [shared, names]));

        foreach (var invalid in new[]
        {
            Keep(SharedMailbox, rows, 0, 1), Keep(SharedMailbox, rows, 0, 1, 1),
            Keep(SharedMailbox, rows, 0, 2, 3), Keep(Namesake, rows, 0, 1, 3),
            Keep("unknown", rows, 0, 1, 3), new RosterResolution(SharedMailbox, []),
            new RosterResolution(SharedMailbox, [new(new(0), First), new(new(1), Second), new(new(4), rows[3])])
        })
        {
            var problems = Review(rows, resolutions: [invalid, names]);
            Assert.Contains(problems, problem => problem.Code == InvalidResolution);
            AssertProblem(problems, SharedMailbox, 0, 1, 3);
        }
        Assert.Contains(Review(rows, resolutions: [shared, shared]), problem => problem.Code == InvalidResolution);
        Assert.Contains(Review(rows, resolutions: [shared, names, shared]), problem => problem.Code == InvalidResolution);
    }

    [Fact]
    public void ChangingComparedValuesOrParticipantsInvalidatesEarlierDecisions()
    {
        var rows = new[] { First, Second };
        var shared = Keep(SharedMailbox, rows, 0, 1);
        Assert.Empty(Review(rows, resolutions: [shared]));
        var revised = Second with { LastName = "Corrected" };
        Assert.Contains(Review([First, revised], resolutions: [shared]), p => p.Code == InvalidResolution);
        Assert.Contains(Review([First], resolutions: [shared]), p => p.Code == InvalidResolution);
        Assert.Contains(Review([Second, First], resolutions: [shared]), p => p.Code == InvalidResolution);
        Assert.Contains(Review([First, Second, revised], resolutions: [shared]), p => p.Code == InvalidResolution);
        Assert.Contains(Review(rows, [Guid.NewGuid(), Guid.NewGuid()], [shared]), p => p.Code == InvalidResolution);
    }

    [Fact]
    public void SessionResolutionsAreBoundToKeysAndCannotBeReusedForStandaloneRequests()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        var rows = new[] { First, Second };
        var shared = new RosterResolution(SharedMailbox, [new(new(RowKey: a), First), new(new(RowKey: b), Second)]);
        Assert.Empty(Review(rows, [a, b], [shared]));
        Assert.Empty(Review([Second, First], [b, a], [shared]));
        Assert.Contains(Review(rows, [a, Guid.NewGuid()], [shared]), p => p.Code == InvalidResolution);
        Assert.Contains(Review(rows, resolutions: [shared]), p => p.Code == InvalidResolution);
        AssertProblem(Review(rows, [a, a]), InvalidKey, 0, 1);
        AssertProblem(Review(rows, [a, Guid.Empty]), InvalidKey, 1);
        AssertProblem(Review(rows, [a]), InvalidKey);
    }

    [Fact]
    public void InputValidationKeepsPositionsAndNeverFoldsAliasesAccentsOrPunctuation()
    {
        var rows = new[]
        {
            First,
            Second with { LastName = " " },
            Third with { FirstName = "invalid\ntext" },
            Third with { Email = "malformed" },
            Third with { Email = "a b@example.invalid" },
            Third with { LastName = new string('a', 257) },
            Third with { Email = "bad@@example.invalid" },
        };
        Assert.Equal([1, 2, 3, 4, 5, 6], Review(rows).Where(p => p.Code == InvalidContact)
            .SelectMany(p => p.Positions).ToArray());
        var distinct = new[]
        {
            First,
            First with { FirstName = "Test One", Email = "shared+tag@example.invalid" },
            First with { LastName = "OFixture de Test", Email = "sh.ared@example.invalid" },
        };
        Assert.Empty(Review(distinct));
    }

    [Fact]
    public void CapacityAppliesToTheCombinedRosterAcrossSeveralSelections()
    {
        var rows = Enumerable.Range(0, Limit).Select(i =>
            new RefTestParticipant($"Synthetic {i}", "Fixture", $"row-{i}@example.invalid")).ToArray();
        var bindings = Enumerable.Range(0, Limit).Select(i => Binding(new(i))).ToArray();
        Assert.Empty(new GroupRosterSelection(bindings).Review(rows));
        AssertProblem(Review([.. rows, First]), Capacity);
        AssertProblem(Review([]), Capacity);
        AssertProblem(Review([First, Second], capacity: 1), Capacity);
        Assert.Empty(Review([First], capacity: 1));
        AssertProblem(Review([First], capacity: Limit + 1), Capacity);
    }

    [Fact]
    public void SelectionSnapshotsInputsAndChecksManualRowsAlongsideTheMembership()
    {
        var binding = Binding(new(1));
        var bindings = new[] { binding };
        var rows = new[] { First, Second };
        var reviewed = new[] { new ReviewedRosterRow(new(0), First), new ReviewedRosterRow(new(1), Second) };
        var resolutions = new[] { new RosterResolution(SharedMailbox, reviewed) };
        var selection = new GroupRosterSelection(bindings, resolutions);
        bindings[0] = default;
        reviewed[1] = reviewed[0];
        resolutions[0] = new RosterResolution(Namesake, reviewed);
        Assert.Empty(selection.Review(rows));
        AssertProblem(new GroupRosterSelection([binding]).Review(rows), SharedMailbox, 0, 1);
        Assert.Contains(selection.Review([First, Third]), p => p.Code == InvalidResolution);
    }

    [Fact]
    public void InvalidOrRepeatedSourceReferencesCannotBeHiddenByLocalCorrections()
    {
        var a = Guid.NewGuid();
        var binding = Binding(new(0));
        var second = Binding(new(1));
        var rows = new[] { First, Second with { Email = Third.Email } };
        AssertProblem(new GroupRosterSelection([binding, binding with { Row = new(1) }]).Review(rows),
            GroupRosterSelection.RepeatedSource, 0, 1);

        foreach (var invalid in new GroupRosterBinding[][]
        {
            [], [default], [binding with { Row = new(-1) }], [binding with { Row = new(2) }],
            [binding with { Row = new(0, a) }], [binding with { Row = new(RowKey: a) }],
            [binding with { Group = new(Guid.Empty, 1) }], [binding with { Member = new(Guid.Empty, 1) }],
            [binding with { Group = new(binding.Group.Id, 0) }], [binding with { Member = new(binding.Member.Id, -1) }],
            [binding, second with { Row = binding.Row }], [binding, second with { Group = new(binding.Group.Id, 3) }],
            Enumerable.Repeat(binding, Limit + 1).ToArray()
        })
            Assert.Contains(new GroupRosterSelection(invalid).Review(rows), p => p.Code == GroupRosterSelection.InvalidBinding);

        var session = new GroupRosterSelection([binding with { Row = new(RowKey: a) }]);
        Assert.Empty(session.Review(rows, [a, Guid.NewGuid()]));
        AssertProblem(session.Review(rows, [Guid.NewGuid(), Guid.NewGuid()]), GroupRosterSelection.InvalidBinding);
        AssertProblem(new GroupRosterSelection([binding]).Review(rows, [a, Guid.NewGuid()]), GroupRosterSelection.InvalidBinding);
    }

    private static GroupRosterBinding Binding(RosterRowReference row) =>
        new(row, new(Guid.NewGuid(), 1), new(Guid.NewGuid(), 1));

    private static RosterResolution Keep(string code, RefTestParticipant[] rows, params int[] positions) =>
        new(code, positions.Select(i => new ReviewedRosterRow(new(i), rows[i])).ToArray());

    private static void AssertProblem(IEnumerable<RosterProblem> problems, string code, params int[] positions) =>
        Assert.Equal(positions, Assert.Single(problems, p => p.Code == code).Positions.ToArray());
}
