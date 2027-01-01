using System.Globalization;
using System.Text.Json;
using System.Text.Json.Nodes;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class TemplateConfigurationTests
{
    private static readonly ScoringRules Scoring = new(80, 1, -1, 0, false, false);
    private static readonly PublicationRules Publication = new(PublicationMode.Immediate, PublicationMode.Manual);
    private static readonly QuestionSelectionSpec Fixed = new(ExamQuestionSelection.Fixed, 2, ["02:3", "1.1"]);

    [Theory]
    [InlineData(ExamQuestionSelection.SharedRandom)]
    [InlineData(ExamQuestionSelection.RandomPerParticipant)]
    [InlineData(ExamQuestionSelection.Fixed)]
    public void SelectionAndNotificationModesRoundTripWithoutDrawingOrScheduling(ExamQuestionSelection mode)
    {
        var selection = mode == ExamQuestionSelection.Fixed ? Fixed : new QuestionSelectionSpec(mode, 2);
        foreach (var invitation in Enum.GetValues<InvitationMode>())
        foreach (var results in new[] { false, true })
        {
            var value = new ReusableExamConfiguration(selection, 30, invitation, results);
            var copy = ReusableExamConfiguration.Deserialize(value.Serialize());
            Assert.Equal(value, copy);
            Assert.Equal(value.GetHashCode(), copy.GetHashCode());
            Assert.Equal(invitation, copy.InvitationMode);
            Assert.Equal(results, copy.SendAutomatedResults);
            if (mode != ExamQuestionSelection.Fixed) Assert.Empty(copy.Questions.Numbers);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void ASeparateDraftSourceCanPreserveExplicitChoicesEqualToDefaults(bool score, bool publication)
    {
        // A future copy action can supply the same choices without saving or fetching a template.
        var source = new { Count = 2, Minutes = 45, Numbers = new[] { " 02:3 ", "1.1" } };
        var draft = ExamDraftConfiguration.From(ExamQuestionSelection.Fixed, source.Count, source.Numbers,
            source.Minutes, InvitationMode.Scheduled, true, score ? Scoring : null, publication ? Publication : null);
        source.Numbers[0] = "changed";
        var copy = ReusableExamConfiguration.Deserialize(draft.Serialize());
        Assert.Equal(new ReusableExamConfiguration(Fixed, 45, InvitationMode.Scheduled, true,
            score ? Scoring : null, publication ? Publication : null), copy);
        Assert.Equal(["02:3", "1.1"], draft.Questions.Numbers);
        Assert.Equal(score ? Scoring : null, copy.ScoringOverride);
        Assert.Equal(publication ? Publication : null, copy.PublicationOverride);
        Assert.True(ExamDraftConfiguration.Compatible(copy, false));
        Assert.True(ExamDraftConfiguration.Compatible(copy, true));
    }

    [Fact]
    public void OrderedNumbersAreDistinctByOrdinalComparisonAndPreserveLeadingZeros()
    {
        var selection = new QuestionSelectionSpec(ExamQuestionSelection.Fixed, 4, [" 01-A ", "1-A", "01-a", "2.3"]);
        Assert.Equal(["01-A", "1-A", "01-a", "2.3"], selection.Numbers);
        Assert.NotEqual(selection, new QuestionSelectionSpec(selection.Mode, 4, selection.Numbers.Reverse().ToArray()));
    }

    [Fact]
    public void SupplementaryCharactersRoundTripButUnpairedSurrogatesCannotChangeDuringEncoding()
    {
        var selection = new QuestionSelectionSpec(ExamQuestionSelection.Fixed, 1, ["01-\U00010400"]);
        var config = new ReusableExamConfiguration(selection, 1, InvitationMode.Disabled, false);
        Assert.Equal(config, ReusableExamConfiguration.Deserialize(config.Serialize()));
        foreach (var invalid in new[] { "01-\uD800", "\uDC00-01" })
            Assert.ThrowsAny<ArgumentException>(() =>
                new QuestionSelectionSpec(ExamQuestionSelection.Fixed, 1, [invalid]));
    }

    [Fact]
    public void TheLargestSelectionFitsEvenWhenQuestionNumbersNeedJsonEscapes()
    {
        var numbers = Enumerable.Range(1, 200)
            .Select(i => i.ToString(CultureInfo.InvariantCulture).PadLeft(256, '\u00e9')).ToArray();
        var configuration = ExamDraftConfiguration.From(ExamQuestionSelection.Fixed, 200, numbers, int.MaxValue,
            InvitationMode.AtOpening, true, Scoring, Publication);
        Assert.Equal(configuration, ReusableExamConfiguration.Deserialize(configuration.Serialize()));
    }

    [Fact]
    public void InvalidModesCountsAndNumberListsCannotBecomeRandomSelections()
    {
        static void Invalid(ExamQuestionSelection mode, int count, params string[] numbers) =>
            Assert.ThrowsAny<ArgumentException>(() => new QuestionSelectionSpec(mode, count, numbers));

        Invalid((ExamQuestionSelection)99, 1);
        Invalid(ExamQuestionSelection.SharedRandom, 0);
        Invalid(ExamQuestionSelection.RandomPerParticipant, 201);
        Invalid(ExamQuestionSelection.RandomPerParticipant, 1, "1");
        Invalid(ExamQuestionSelection.SharedRandom, 1, "1");
        Invalid(ExamQuestionSelection.Fixed, 1);
        Invalid(ExamQuestionSelection.Fixed, 1, "1", "2");
        Invalid(ExamQuestionSelection.Fixed, 2, "1", " 1 ");
        foreach (var number in new[] { null!, "", " ", "1,2", "\t1", "1\n2", new string('1', 257) })
            Invalid(ExamQuestionSelection.Fixed, 1, number);
    }

    [Fact]
    public void InvalidTimingAndScoringAreRejectedBeforeTheDraftCanBeSaved()
    {
        Assert.ThrowsAny<ArgumentException>(() => new ReusableExamConfiguration(null!, 1, InvitationMode.Disabled, true));
        Assert.ThrowsAny<ArgumentException>(() => new ReusableExamConfiguration(Fixed, 0, InvitationMode.Disabled, true));
        Assert.ThrowsAny<ArgumentException>(() => new ReusableExamConfiguration(Fixed, 1, (InvitationMode)99, true));
        foreach (var invalid in new[]
                 {
                     Scoring with { PassingPercentage = 101 }, Scoring with { Correct = 2 },
                     Scoring with { InCorrect = 0 }, Scoring with { NotAnswered = -2 },
                     Scoring with { InCorrect = 0, PenalizeGuessingStrategy = true, NegativeScore = true }
                 })
            Assert.ThrowsAny<ArgumentException>(() =>
                new ReusableExamConfiguration(Fixed, 1, InvitationMode.Disabled, false, invalid));
    }

    [Fact]
    public void PublicationRulesMustFitAtLeastOneDestinationAndAreNeverSilentlyConverted()
    {
        foreach (var score in Enum.GetValues<PublicationMode>().Append((PublicationMode)99))
        foreach (var review in Enum.GetValues<PublicationMode>().Append((PublicationMode)99))
        {
            var rules = new PublicationRules(score, review);
            ReusableExamConfiguration Create() => new(Fixed, 30, InvitationMode.Disabled, true, null, rules);
            if (!rules.IsValid(false) && !rules.IsValid(true))
            {
                Assert.ThrowsAny<ArgumentException>(Create);
                continue;
            }

            var copy = ReusableExamConfiguration.Deserialize(Create().Serialize());
            Assert.Equal(rules, copy.PublicationOverride);
            Assert.Equal(rules.IsValid(false), ExamDraftConfiguration.Compatible(copy, false));
            Assert.Equal(rules.IsValid(true), ExamDraftConfiguration.Compatible(copy, true));
        }
    }

    [Fact]
    public void VersionOneContainsOnlyReusableChoices()
    {
        static void Fields(JsonObject value, params string[] expected) =>
            Assert.Equal(expected.Order(), value.Select(property => property.Key).Order());

        var document = JsonNode.Parse(FullDocument())!.AsObject();
        Assert.Equal(1, document["Version"]!.GetValue<int>());
        Fields(document, "Version", "Questions", "MaxTimeInMinutes", "InvitationMode",
            "SendAutomatedResults", "ScoringOverride", "PublicationOverride");
        Fields(document["Questions"]!.AsObject(), "Mode", "Count", "Numbers");
        Fields(document["ScoringOverride"]!.AsObject(), "PassingPercentage", "InCorrect", "NotAnswered",
            "NegativeScore", "PenalizeGuessingStrategy");
        Fields(document["PublicationOverride"]!.AsObject(), "Score", "Review");
    }

    [Fact]
    public void UnknownDuplicateMissingOrInvalidDocumentFieldsNeverProduceAUsableDraft()
    {
        var json = FullDocument();
        static void Reject(string value) =>
            Assert.ThrowsAny<JsonException>(() => ReusableExamConfiguration.Deserialize(value));
        Reject("null");
        Reject("{}");
        Reject(json.Insert(1, "\"Version\":1,"));
        Reject(new string(' ', ReusableExamConfiguration.MaxDocumentLength) + json);
        Action<JsonObject>[] edits =
        [
            d => d["Version"] = 2,
            d => d["Participants"] = new JsonArray(),
            d => d["MaxTimeInMinutes"] = (long)int.MaxValue + 1,
            d => d["InvitationMode"] = 99,
            d => d.Remove("SendAutomatedResults"),
            d => d["SendAutomatedResults"] = 1,
            d => d["Questions"]!["SharedQuestionIds"] = new JsonArray(),
            d => d["Questions"]!["Count"] = 3,
            d => d["Questions"]!["Numbers"]![1] = "02:3",
            d => d["ScoringOverride"]!["Correct"] = 1,
            d => d["ScoringOverride"]!["InCorrect"] = 2,
            d => d["PublicationOverride"]!["FrozenAtUtc"] = 0,
            d => d["PublicationOverride"]!["Review"] = 99
        ];
        foreach (var edit in edits)
        {
            var document = JsonNode.Parse(json)!.AsObject();
            edit(document);
            Reject(document.ToJsonString());
        }
    }

    private static string FullDocument() =>
        new ReusableExamConfiguration(Fixed, 30, InvitationMode.Scheduled, true, Scoring, Publication).Serialize();
}
