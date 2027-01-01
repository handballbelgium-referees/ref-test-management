using System.Text.Json;
using System.Text.Json.Nodes;
using Handball.Belgium.RefTestManagement.Application.Privacy;
using Handball.Belgium.RefTestManagement.Application.Settings;
using static Handball.Belgium.RefTestManagement.UnitTests.SettingsCatalogDocumentationTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class FeatureDocumentationTests
{
    private static readonly string[] Languages = ["en", "nl", "fr", "de"];

    [Fact]
    public void MandatoryMailboxDecisionsHaveLocalizedEffectsAndNoOptionalSwitch()
    {
        var actions = Enum.GetNames<MailboxReviewAction>().Select(JsonNamingPolicy.CamelCase.ConvertName);
        var paths = actions.SelectMany(action => new[] { $"mailboxReview.actions.{action}", $"mailboxReview.effects.{action}" })
            .Concat(["mailboxReview.privateRecord", "mailboxReview.resolved", "mailboxReview.errors.unknownOutcome"]);
        Assert.Empty(LocalizationGaps(ReadLocales(), paths));
        Assert.DoesNotContain(FeatureCatalog.All, item => item.Key.Contains("MailboxReview", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(ReadGuide("FEATURE-TOGGLES.md"), line => line.Contains("privacy:review-mailbox", StringComparison.Ordinal));
    }

    [Fact]
    public void GuideMapsEveryDeployedKeyToItsOwnerDefaultAndActivationBoundary()
    {
        Assert.Empty(DocumentationGaps(ReadGuide("FEATURE-TOGGLES.md")));
        foreach (var feature in FeatureCatalog.All)
        {
            var entry = SettingCatalog.Get(feature.Id);
            Assert.Equal(feature.Key, entry.Key);
            Assert.Equal(SettingKind.Boolean, entry.Kind);
            Assert.Equal(SettingAccess.Live, entry.Access);
            Assert.Equal(SettingConsumer.Both, entry.Consumer);
            Assert.Equal(feature.DefaultEnabled, FeatureSelection.Defaults[feature.Id]);
        }
    }

    [Fact]
    public void OmittedOrOrphanedKeysAndIncompleteMetadataFailTheGuideCheck()
    {
        var lines = ReadGuide("FEATURE-TOGGLES.md");
        var first = FeatureCatalog.All[0];
        var row = Array.FindIndex(lines, line => line.StartsWith($"| `{first.Key}` |", StringComparison.Ordinal));
        Assert.True(row >= 0);
        Assert.NotEmpty(DocumentationGaps(lines.Where((_, index) => index != row)));
        Assert.NotEmpty(DocumentationGaps(lines.Append(lines[row].Replace(first.Key, "Features:FutureChoice", StringComparison.Ordinal))));
        foreach (var column in new[] { 1, 2, 3, 4 })
        {
            var incomplete = lines[row].Split('|');
            incomplete[column] = " ";
            Assert.NotEmpty(DocumentationGaps(lines.Select((line, index) =>
                index == row ? string.Join('|', incomplete) : line)));
        }
    }

    private static IEnumerable<string> DocumentationGaps(IEnumerable<string> lines)
    {
        var expected = FeatureCatalog.All.ToDictionary(feature => $"`{feature.Key}`", StringComparer.Ordinal);
        foreach (var line in lines.Where(line => line.StartsWith("| `Features:", StringComparison.Ordinal)))
        {
            var columns = line.Trim('|').Split('|', StringSplitOptions.TrimEntries);
            if (columns.Length != 6 || columns.Any(string.IsNullOrWhiteSpace) ||
                !expected.Remove(columns[0], out var feature) || columns[1] != feature.Owner ||
                columns[2] != (feature.DefaultEnabled ? "On" : "Off") ||
                columns[3] != (feature.Impact == FeatureImpactKind.StaffAction ? "Staff action" : feature.Impact.ToString()))
                yield return columns[0];
        }
        foreach (var missing in expected.Keys) yield return missing;
    }

    [Fact]
    public void EachFeatureHasLocalizedLabelsHelpAndImpactForAllSupportedLanguages()
    {
        Assert.Empty(LocalizationGaps(ReadLocales()));
        foreach (var definition in FeatureCatalog.All)
        {
            var on = FeatureImpact.Describe(definition, FeatureSelection.Defaults.With(definition.Id, true));
            var off = FeatureImpact.Describe(definition, FeatureSelection.Defaults.With(definition.Id, false));
            Assert.False(off.Configured);
            Assert.False(off.Available);
            Assert.Equal(on.Existing, off.Existing);
            Assert.Equal(on.Queue, off.Queue);
            Assert.Equal(on.QueueId, off.QueueId);
            Assert.Equal(off.Queue != QueueEffect.Unchanged, off.QueueId.HasValue);
            if (off.QueueId is { } dispatch)
                Assert.Equal(FeatureImpactKind.Dispatch, FeatureCatalog.Get(dispatch).Impact);
        }
    }

    [Fact]
    public void MissingLanguageLabelExplanationOrConsequenceLeavesAnExplicitGap()
    {
        var locales = ReadLocales();
        locales.Remove("de");
        locales["en"]["settingsCatalog"]!["label"]!.AsObject().Remove("Features_CreateStandalone");
        locales["fr"]["settingsCatalog"]!["help"]!["FEATURE_CREATE_BATCH"] = " ";
        locales["nl"]["settingsFeatures"]!["queue"]!.AsObject().Remove("REQUIRE_NEW_REPORT");
        var gaps = LocalizationGaps(locales).ToArray();
        Assert.Contains("de", gaps);
        Assert.Contains("en.settingsCatalog.label.Features_CreateStandalone", gaps);
        Assert.Contains("fr.settingsCatalog.help.FEATURE_CREATE_BATCH", gaps);
        Assert.Contains("nl.settingsFeatures.queue.REQUIRE_NEW_REPORT", gaps);
    }

    internal static Dictionary<string, JsonNode> ReadLocales() => Languages.ToDictionary(language => language,
        language => JsonNode.Parse(File.ReadAllText(Path.Combine(RepositoryRoot(),
            "RefTestManagement.Ui", "public", "i18n", $"{language}.json")))!);

    internal static IEnumerable<string> LocalizationGaps(Dictionary<string, JsonNode> locales,
        IEnumerable<string>? requiredPaths = null)
    {
        foreach (var language in Languages)
        {
            if (!locales.TryGetValue(language, out var locale))
            {
                yield return language;
                continue;
            }
            foreach (var path in (requiredPaths ?? RequiredPaths()).Distinct(StringComparer.Ordinal))
            {
                JsonNode? node = locale;
                foreach (var part in path.Split('.')) node = node?[part];
                if (node is not JsonValue text || !text.TryGetValue<string>(out var value) || string.IsNullOrWhiteSpace(value))
                    yield return $"{language}.{path}";
            }
        }
    }

    private static IEnumerable<string> RequiredPaths()
    {
        var field = JsonNamingPolicy.SnakeCaseUpper;
        yield return "settingsCatalog.group.features";
        foreach (var feature in FeatureCatalog.All)
        {
            var impact = FeatureImpact.Describe(feature, FeatureSelection.Defaults);
            yield return $"settingsCatalog.label.{feature.Key.Replace(':', '_')}";
            yield return $"settingsCatalog.help.{field.ConvertName(feature.Id.ToString())}";
            yield return $"settingsFeatures.subgroup.{feature.Group}";
            yield return $"settingsFeatures.existing.{field.ConvertName(impact.Existing.ToString())}";
            if (impact.Queue != QueueEffect.Unchanged)
                yield return $"settingsFeatures.queue.{field.ConvertName(impact.Queue.ToString())}";
        }
    }
}
