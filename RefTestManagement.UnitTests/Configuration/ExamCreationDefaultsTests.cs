using System.Text.Json;
using System.Text.Json.Nodes;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using HotChocolate.Execution;
using HotChocolate.Types;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Handball.Belgium.RefTestManagement.Security.Permissions.RefTests;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionMutationHost;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ExamCreationDefaultsTests
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;
    private const string Query = """
        query CreationDefaults($inSession: Boolean!) {
          examCreationDefaults(inSession: $inSession) {
            __typename validitySeconds marker
            scoring { passingPercentage correct inCorrect notAnswered negativeScore penalizeGuessingStrategy }
            publication { score review revision scoreModes reviewModes }
          }
        }
        """;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ReviewBindsOnlyTheChoicesForTheSelectedScope(bool session)
    {
        var defaults = SettingsBaseline.Default.Values;
        var draft = ExamCreationDefaults.From(defaults, session);
        Assert.False(string.IsNullOrWhiteSpace(draft.Marker));
        draft.EnsureReviewed(null);
        draft.EnsureReviewed(draft.Marker);
        var changed = new PublicationRules(PublicationMode.Manual, PublicationMode.Manual);
        var unrelated = defaults with
        {
            BatchSize = 25, PollingIntervalSeconds = 12, DelayMinutes = 44,
            EnabledLanguages = ["en", "nl"],
            Standalone = session ? changed : defaults.Standalone,
            Session = session ? defaults.Session : changed
        };
        draft.EnsureReviewed(ExamCreationDefaults.From(unrelated, session).Marker);
        foreach (var values in new[]
        {
            defaults with { ValiditySeconds = 86401 },
            defaults with { Scoring = defaults.Scoring with { PassingPercentage = 77 } },
            defaults with { Scoring = defaults.Scoring with { NotAnswered = -1 } },
            defaults with { Standalone = changed, Session = changed }
        })
        {
            var stale = Assert.Throws<SettingsValidationException>(() =>
                ExamCreationDefaults.From(values, session).EnsureReviewed(draft.Marker));
            Assert.Equal("CREATION_DEFAULTS_STALE", stale.Code);
        }
        var sameRules = defaults with { Standalone = changed, Session = changed };
        Assert.NotEqual(ExamCreationDefaults.From(sameRules, true).Marker,
            ExamCreationDefaults.From(sameRules, false).Marker);
    }

    [Fact]
    public async Task OnlyLiveCreatorsSeeTheDraftAndItsSchemaExcludesAdministrativeFields()
    {
        await using var host = await StartAsync();
        using var anonymous = await ExecuteGraphQlWithVariablesAsync(host.Client, Query,
            new { inSession = true }, Cancellation);
        Assert.NotEmpty(GraphQlErrors(anonymous));
        using var denied = await ExecuteGraphQlWithVariablesAsync(host.Client, Query,
            new { inSession = true }, Cancellation, ViewList);
        Assert.NotEmpty(GraphQlErrors(denied));
        host.Revoked.Add(Create);
        using var revoked = await ExecuteGraphQlWithVariablesAsync(host.Client, Query,
            new { inSession = true }, Cancellation, Create);
        Assert.NotEmpty(GraphQlErrors(revoked));
        host.Revoked.Clear();
        var draft = await Review(host, true);

        await using var provider = BuildApiSchemaProvider();
        var executors = provider.GetRequiredService<IRequestExecutorProvider>();
        var executor = await executors.GetExecutorAsync(Assert.Single(executors.SchemaNames), Cancellation);
        var type = executor.Schema.Types.GetType<IComplexTypeDefinition>(draft.GetProperty("__typename").GetString()!);
        Assert.Equal(new[] { "marker", "publication", "scoring", "validitySeconds" },
            type.Fields.Where(f => !f.IsIntrospectionField).Select(f => f.Name).Order(StringComparer.Ordinal));
        await host.Fixture.AssertEmptyAsync();
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task OnlyReviewedOrLegacyRequestsCanFreezeTheCurrentDefaults(bool session, bool legacy)
    {
        await using var host = await StartAsync();
        var input = Draft(session);
        var initial = await Review(host, session);
        if (!legacy)
            input["expectedCreationMarker"] = initial.GetProperty("marker").GetString();
        var publication = new PublicationRules(PublicationMode.Manual, PublicationMode.Manual);
        host.Values = host.Values with
        {
            ValiditySeconds = 432007,
            Scoring = host.Values.Scoring with { PassingPercentage = 76 },
            Standalone = session ? host.Values.Standalone : publication,
            Session = session ? publication : host.Values.Session
        };
        if (!legacy)
        {
            using var stale = await Submit(host, input, session);
            var error = Assert.Single(GraphQlErrors(stale));
            Assert.Equal("CREATION_DEFAULTS_STALE", error.GetProperty("extensions").GetProperty("code").GetString());
            Assert.Equal(0, host.Draws);
            Assert.Equal(0, host.Published);
            await host.Fixture.AssertEmptyAsync();

            var reviewed = await Review(host, session);
            Assert.Equal(432007, reviewed.GetProperty("validitySeconds").GetInt32());
            Assert.Equal(76, reviewed.GetProperty("scoring").GetProperty("passingPercentage").GetInt32());
            var rules = reviewed.GetProperty("publication");
            Assert.Equal("MANUAL", rules.GetProperty("score").GetString());
            Assert.Equal("MANUAL", rules.GetProperty("review").GetString());
            Assert.Equal(1, rules.GetProperty("revision").GetInt32());
            Assert.Equal(session ? 3 : 2, rules.GetProperty("scoreModes").GetArrayLength());
            Assert.Equal(2, rules.GetProperty("reviewModes").GetArrayLength());
            input["expectedCreationMarker"] = reviewed.GetProperty("marker").GetString();
            host.Values = host.Values with { BatchSize = 40 };
        }

        using var confirmed = await Submit(host, input, session);
        Assert.Empty(GraphQlErrors(confirmed));
        await using var db = host.Fixture.CreateDbContext();
        var attempt = await db.RefTests.SingleAsync(Cancellation);
        Assert.Equal(432007L, attempt.Schedule!.ValiditySeconds);
        Assert.Equal(76, attempt.ScoringPolicy!.Rules.PassingPercentage);
        Assert.Equal(publication, attempt.PublicationPolicy!.Rules);
        Assert.Equal(1, attempt.PublicationPolicy.Revision);
        if (!session)
            return;

        var receipt = Receipt(confirmed);
        host.Values = SettingsBaseline.Default.Values;
        using var replayed = await Submit(host, input, true);
        Assert.Empty(GraphQlErrors(replayed));
        var replay = Receipt(replayed);
        Assert.True(replay.GetProperty("replayed").GetBoolean());
        Assert.Equal(receipt.GetProperty("rows").GetRawText(), replay.GetProperty("rows").GetRawText());
        Assert.Equal(1, host.Draws);
        await host.Fixture.AssertSingleSubmissionAsync(1);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SwitchChangedSinceReviewBlocksSubmissionWithoutDisclosingAvailabilityInDefaults(bool session)
    {
        await using var host = await StartAsync();
        var input = Draft(session);
        input["expectedCreationMarker"] = (await Review(host, session)).GetProperty("marker").GetString();
        var id = session ? SettingId.FeatureCreateSessions : SettingId.FeatureCreateStandalone;
        host.Values = host.Values with { Features = host.Values.Features.With(id, false) };
        var unchanged = await Review(host, session);
        Assert.Equal(input["expectedCreationMarker"]!.GetValue<string>(), unchanged.GetProperty("marker").GetString());
        using var denied = await Submit(host, input, session);
        input.Remove("expectedCreationMarker");
        using var legacy = await Submit(host, input, session);
        foreach (var response in new[] { denied, legacy })
        {
            var error = Assert.Single(GraphQlErrors(response));
            Assert.Equal(FeatureAccess.Disabled, error.GetProperty("extensions").GetProperty("code").GetString());
        }
        Assert.Equal(0, host.Draws);
        await using var db = host.Fixture.CreateDbContext();
        Assert.False(await db.RefTests.AnyAsync(Cancellation));
        Assert.False(await db.ExamSessions.AnyAsync(Cancellation));
        Assert.False(await db.Jobs.AnyAsync(Cancellation));
        Assert.False(await db.RefTestTitles.AnyAsync(Cancellation));
        Assert.False(await db.AuditEvents.AnyAsync(Cancellation));
        await Review(host, !session);
    }

    private static JsonElement Receipt(JsonDocument result) =>
        result.RootElement.GetProperty("data").GetProperty("createExamSession").GetProperty("examSessionReceipt");

    private static async Task<JsonElement> Review(ExamSessionMutationHost host, bool session)
    {
        using var result = await ExecuteGraphQlWithVariablesAsync(host.Client, Query,
            new { inSession = session }, Cancellation, Create);
        Assert.Empty(GraphQlErrors(result));
        return result.RootElement.GetProperty("data").GetProperty("examCreationDefaults").Clone();
    }

    private static Task<JsonDocument> Submit(ExamSessionMutationHost host, JsonObject input, bool session) =>
        session ? host.SubmitAsync("createExamSession", input, Create, CreateExamSession, Approve)
            : ExecuteGraphQlWithVariablesAsync(host.Client, """
                mutation Confirm($input: CreateRefTestsInput!) {
                  createRefTests(input: $input) { createRefTestsResult { successfullyCreated failed } }
                }
                """, new { input }, Cancellation, Create, Approve);

    private static JsonObject Draft(bool session)
    {
        var input = JsonSerializer.SerializeToNode(CreateInput())!.AsObject();
        if (session)
            return input;
        input.Remove("requestId");
        input.Remove("name");
        input.Remove("selection");
        input["randomQuestionsForEachUser"] = false;
        input["rows"]![0]!.AsObject().Remove("rowKey");
        input["users"] = input["rows"]!.DeepClone();
        input.Remove("rows");
        return input;
    }
}
