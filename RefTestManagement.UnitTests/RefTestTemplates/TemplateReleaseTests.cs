using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.EntityFrameworkCore;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;
using static Handball.Belgium.RefTestManagement.UnitTests.TemplateRequests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class TemplateReleaseTests(ITestOutputHelper output)
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    [Fact]
    public async Task RecheckGrantsAndDistinguishMissingNumbersFromAnAmbiguousOrUnavailableSource()
    {
        await using var host = await TemplateApiHost.StartAsync(Ct);
        host.Enable();
        var saved = await SaveAsync(host);
        var id = saved.GetProperty("id").GetGuid();
        var before = host.PermissionChecks;
        var atLookup = before;
        host.DuringLookup = () => atLookup = host.PermissionChecks;
        host.ResolveNumbers = numbers => [Match(numbers[1])];
        var preview = await PreviewAsync(host, id);
        Assert.True(before < atLookup && atLookup < host.PermissionChecks);
        output.WriteLine($"Fixed preview live permission checks before lookup: {atLookup - before}, " +
            $"after lookup: {host.PermissionChecks - atLookup}.");
        var problem = Assert.Single(preview.GetProperty("problems").EnumerateArray());
        Assert.Equal("REFTEST_QUESTIONS_MISSING", problem.GetProperty("code").GetString());
        Assert.Equal(0, problem.GetProperty("position").GetInt32());
        Assert.Equal(["02.b", "01-a"], preview.GetProperty("specificQuestionNumbers").EnumerateArray()
            .Select(number => number.GetString()));
        await SaveAsync(host, id, expectedError: "REFTEST_QUESTIONS_MISSING");
        host.ResolveNumbers = numbers => [Match(numbers[0]), Match(numbers[0])];
        await PreviewAsync(host, id, expectedError: "REFTEST_QUESTIONS_UNAVAILABLE");
        host.ResolveNumbers = _ => throw new TimeoutException();
        await SaveAsync(host, id, expectedError: "REFTEST_QUESTIONS_UNAVAILABLE");
        host.ResolveNumbers = null;
        host.DuringLookup = () => host.Revoked.Add(Permissions.Templates.Edit);
        await SaveAsync(host, id, expectedError: "TEMPLATE_FORBIDDEN");
        Assert.Equal(1, (await host.Database.Db.RefTestTemplates.SingleAsync(Ct)).Version);
        Assert.Equal(1, await host.Database.Db.AuditEvents.CountAsync(Ct));
        Assert.False(await host.Database.Db.Jobs.AnyAsync(Ct));

        static Question Match(string number) => new("resolved", new Dictionary<string, string>(), []) { Number = number };
    }

    [Fact]
    public async Task DuplicateNamesStaleReviewsAndCompetingUpdatesDoNotReplaceTheReviewedVersion()
    {
        await using var host = await TemplateApiHost.StartAsync(Ct);
        host.Enable();
        var saved = await SaveAsync(host);
        var id = saved.GetProperty("id").GetGuid();
        await SaveAsync(host, name: "  FINALS  ", expectedError: "TEMPLATE_NAME_TAKEN");
        var initial = await PreviewAsync(host, id);
        var marker = initial.GetProperty("defaults").GetProperty("marker").GetString()!;
        host.Values = host.Values with { ValiditySeconds = 36_001 };
        var lookups = host.Lookups;
        await SaveAsync(host, id, marker: marker, expectedError: "CREATION_DEFAULTS_STALE");
        Assert.Equal(lookups, host.Lookups);
        var refreshed = await PreviewAsync(host, id);
        Assert.NotEqual(marker, refreshed.GetProperty("defaults").GetProperty("marker").GetString());
        Assert.Equal(36_001, refreshed.GetProperty("defaults").GetProperty("validitySeconds").GetInt32());
        await SaveAsync(host, id, threshold: 94);
        await SaveAsync(host, id, threshold: 75, expectedError: "TEMPLATE_CONFLICT");
        var current = await PreviewAsync(host, id, "2");
        Assert.Equal(94, current.GetProperty("scoringOverride").GetProperty("passingPercentage").GetInt32());
        Assert.Equal(2, await host.Database.Db.AuditEvents.CountAsync(Ct));
    }

    [Fact]
    public async Task AnUnsupportedSelectionRevisionCannotBeAppliedOrOverwrittenButCanBeRetired()
    {
        await using var host = await TemplateApiHost.StartAsync(Ct);
        host.Enable();
        var id = (await SaveAsync(host)).GetProperty("id").GetGuid();
        var db = host.Database.Db;
        var original = await db.RefTestTemplates.AsNoTracking().SingleAsync(Ct);
        var document = original.Configuration.Serialize();
        Assert.Equal(original.Configuration, ReusableExamConfiguration.Deserialize(document));
        var newer = document.Replace("\"Version\":1", "\"Version\":2", StringComparison.Ordinal);
        Assert.NotEqual(document, newer);
        await db.RefTestTemplates.Where(t => t.Id == id)
            .ExecuteUpdateAsync(update => update.SetProperty(t => EF.Property<string>(t, "_document"), newer), Ct);
        var lookups = host.Lookups;
        await PreviewAsync(host, id, expectedError: "TEMPLATE_UNREADABLE");
        await SaveAsync(host, id, expectedError: "TEMPLATE_UNREADABLE");
        await RetireAsync(host, id, "1");
        Assert.Equal(lookups, host.Lookups);
        Assert.NotNull((await db.RefTestTemplates.SingleAsync(Ct)).RetiredAtUtc);
        Assert.Equal(2, await db.AuditEvents.CountAsync(Ct));
    }

    [Fact]
    public async Task AnOrdinarySourceCanBuildADraftAndCheckNumbersWithoutAFeatureOrTemplateDependency()
    {
        Assert.Equal(48, FeatureCatalog.All.Length);
        Assert.Equal([SettingId.FeatureTemplates, SettingId.FeatureManageParticipantGroups,
                SettingId.FeatureImportParticipantGroups],
            FeatureCatalog.All.Where(item => !item.DefaultEnabled).Select(item => item.Id));
        Assert.DoesNotContain(FeatureCatalog.All, item => item.Action is "DuplicateExam" or "BalancedGeneration");
        var source = new ExamSessionSettings(2, 30, ExamQuestionSelection.Fixed,
            ["02.b", "01-a"], ["materialized-1", "materialized-2"], true, false, null);
        var config = ExamDraftConfiguration.From(source.Selection, source.NumberOfQuestions, source.SpecificQuestionNumbers,
            source.MaxTimeInMinutes, InvitationMode.AsSoonAsEligible, source.SendAutomatedResults, null, null);
        Assert.Equal(source.SpecificQuestionNumbers, config.Questions.Numbers);
        Assert.DoesNotContain("materialized-", config.Serialize());
        Assert.True(ExamDraftConfiguration.Compatible(config, true));
        Assert.True(ExamDraftConfiguration.Compatible(config, false));
        Assert.False(SettingsBaseline.Default.Values.Features.Available(SettingId.FeatureTemplates));
        var lookups = 0;
        var questions = System.Reflection.DispatchProxy.Create<IIhfRulesQuestionsService, ExamSessionFixture.ServiceProxy>();
        ((ExamSessionFixture.ServiceProxy)(object)questions).Call = (method, args) =>
        {
            lookups++;
            Assert.Equal(nameof(IIhfRulesQuestionsService.GetQuestionsByNumberAsync), method);
            return Task.FromResult(((List<string>)args[0]!).Select(number =>
                new Question("source-" + number, new Dictionary<string, string>(), []) { Number = number }).ToList());
        };
        Assert.Empty(await FixedQuestionSelection.MissingPositionsAsync(questions, config.Questions, Ct));
        foreach (var mode in new[] { ExamQuestionSelection.SharedRandom, ExamQuestionSelection.RandomPerParticipant })
        {
            var random = ExamDraftConfiguration.From(mode, 2, null, 30, InvitationMode.Disabled, false, null, null);
            Assert.Equal(mode, random.Questions.Mode);
            Assert.Empty(random.Questions.Numbers);
            Assert.Empty(await FixedQuestionSelection.MissingPositionsAsync(questions, random.Questions, Ct));
        }
        Assert.Equal(1, lookups);
    }
}

internal static class TemplateRequests
{
    internal static async Task<JsonElement> SaveAsync(TemplateApiHost host, Guid? id = null, int threshold = 81,
        string name = "Finals", string? marker = null, string? expectedError = null)
    {
        const string create = """
            mutation Create($input: CreateRefTestTemplateInput!) {
              saved: createRefTestTemplate(input: $input) { id version errorCode }
            }
            """;
        const string update = """
            mutation Update($input: UpdateRefTestTemplateInput!) {
              saved: updateRefTestTemplate(input: $input) { id version errorCode }
            }
            """;
        var configuration = new
        {
            selection = "FIXED", numberOfQuestions = 2, specificQuestionNumbers = new[] { "02.b", "01-a" },
            maxTimeInMinutes = 30, invitationMode = "AS_SOON_AS_ELIGIBLE", sendAutomatedResults = true,
            scoringOverride = new { passingPercentage = threshold, inCorrect = -1, notAnswered = 0,
                negativeScore = false, penalizeGuessingStrategy = false },
            publicationOverride = new { score = "MANUAL", review = "MANUAL" }
        };
        var expectedCreationMarker = marker ?? ExamCreationDefaults.From(host.Values, true).Marker;
        object input = id.HasValue
            ? new { name, inSession = true, expectedCreationMarker, configuration, id, expectedVersion = "1" }
            : new { name, inSession = true, expectedCreationMarker, configuration };
        using var result = await host.CallAsync(id.HasValue ? update : create, new { input }, Permissions.Superadmin);
        Assert.Empty(GraphQlErrors(result));
        var saved = result.RootElement.GetProperty("data").GetProperty("saved");
        Assert.Equal(expectedError, saved.GetProperty("errorCode").GetString());
        return saved.Clone();
    }

    internal static async Task<JsonElement> PreviewAsync(TemplateApiHost host, Guid id, string version = "1",
        string? expectedError = null, bool inSession = true)
    {
        using var result = await host.CallAsync("""
            query Preview($id: UUID!, $version: String!, $inSession: Boolean!) {
              preview: previewRefTestTemplate(id: $id, expectedVersion: $version, inSession: $inSession) {
                version selection numberOfQuestions specificQuestionNumbers maxTimeInMinutes
                invitationMode sendAutomatedResults problems { field code position }
                scoringOverride { passingPercentage inCorrect notAnswered negativeScore penalizeGuessingStrategy }
                publicationOverride { score review }
                defaults {
                  marker validitySeconds
                  scoring { passingPercentage correct inCorrect notAnswered negativeScore penalizeGuessingStrategy }
                  publication { score review revision }
                }
              }
            }
            """, new { id, version, inSession }, Permissions.Superadmin);
        if (expectedError is not null)
        {
            Assert.Equal(expectedError, Assert.Single(GraphQlErrors(result)).GetProperty("extensions").GetProperty("code").GetString());
            Assert.False(result.RootElement.TryGetProperty("data", out var data) && data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty("preview", out var disclosed) && disclosed.ValueKind != JsonValueKind.Null);
            return default;
        }
        Assert.Empty(GraphQlErrors(result));
        return result.RootElement.GetProperty("data").GetProperty("preview").Clone();
    }

    internal static async Task RetireAsync(TemplateApiHost host, Guid id, string version)
    {
        using var result = await host.CallAsync("""
            mutation Retire($input: RetireRefTestTemplateInput!) {
              retireRefTestTemplate(input: $input) { version errorCode }
            }
            """, new { input = new { id, inSession = true, expectedVersion = version } }, Permissions.Superadmin);
        Assert.Empty(GraphQlErrors(result));
        Assert.Null(result.RootElement.GetProperty("data").GetProperty("retireRefTestTemplate").GetProperty("errorCode").GetString());
    }
}
