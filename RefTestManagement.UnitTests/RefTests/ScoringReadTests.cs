using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using HotChocolate.Execution;
using HotChocolate.Types;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using static Handball.Belgium.RefTestManagement.Security.Permissions.RefTests;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>Exercise the projected list and the independent by-ID data loader through the staff schema.</summary>
public sealed class ScoringReadTests
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;
    private static readonly DateTime Now = new(2031, 2, 1, 12, 0, 0, DateTimeKind.Utc);
    private const string Fields = """
        id percentage scoringOutcome
        scoringPolicy { passingPercentage correct inCorrect notAnswered negativeScore penalizeGuessingStrategy
                        origin frozenAtUtc version }
        """;

    [Fact]
    public async Task PublicationRequiresLiveDetailAndOnlyResolvesOnSingleAttemptReads()
    {
        await using var host = await ExamSessionMutationHost.StartAsync();
        host.Fixture.Now = Now.AddHours(1);
        await using (var db = host.Fixture.CreateDbContext())
        {
            var title = RefTestTitle.Create("Publication");
            var test = RefTest.Create(title.Id, "Test", "Fixture", "test@example.invalid", 1, 30, ["q"],
                false, false, now: Now, scoringPolicy: RefTestScoringPolicy.Confirm(new(), Now));
            test.FreezePublication(RefTestPublicationDefaults.Freeze(false, Now));
            test.AcceptPrivacyNotice("v1", Now);
            test.Start("v1", Now);
            test.Complete(0, 0, 1, 0, [], ["q"], [], now: Now.AddMinutes(1));
            test.ApplyPublication(new(test.CompletionId!.Value,
                new PublicationStamp(Now.AddMinutes(1), PublicationTrigger.Completion, null)));
            db.AddRange(title, test);
            await db.SaveChangesAsync(Cancellation);
        }

        using var list = await ExecuteGraphQlAsync(host.Client,
            "{ refTests(first: 1) { nodes { id publication { scorePublishedAtUtc } } } }", Cancellation, All);
        Assert.Empty(GraphQlErrors(list));
        var row = list.RootElement.GetProperty("data").GetProperty("refTests").GetProperty("nodes")[0];
        Assert.Equal(JsonValueKind.Null, row.GetProperty("publication").ValueKind);
        const string query = """
            query($id: ID!) {
              refTest(id: $id) { ... on RefTest { state: publication {
                policy { score review revision } examSessionId cycle scoreBlock reviewBlock
                scorePublishedAtUtc scoreTrigger reviewPublishedAtUtc needsReview
              } } }
            }
            """;
        var variables = new { id = row.GetProperty("id").GetString() };
        using var allowed = await ExecuteGraphQlWithVariablesAsync(host.Client, query, variables, Cancellation, ViewDetail);
        Assert.Empty(GraphQlErrors(allowed));
        var state = allowed.RootElement.GetProperty("data").GetProperty("refTest").GetProperty("state");
        Assert.Equal("MANUAL", state.GetProperty("policy").GetProperty("review").GetString());
        Assert.Equal(JsonValueKind.Null, state.GetProperty("examSessionId").ValueKind);
        Assert.Equal(JsonValueKind.Null, state.GetProperty("cycle").ValueKind);
        Assert.Equal(JsonValueKind.Null, state.GetProperty("scoreBlock").ValueKind);
        Assert.Equal("AWAITING_STAFF", state.GetProperty("reviewBlock").GetString());
        Assert.Equal(Now.AddMinutes(1), state.GetProperty("scorePublishedAtUtc").GetDateTime());
        Assert.Equal("COMPLETION", state.GetProperty("scoreTrigger").GetString());
        Assert.Equal(JsonValueKind.Null, state.GetProperty("reviewPublishedAtUtc").ValueKind);
        Assert.False(state.GetProperty("needsReview").GetBoolean());
        host.Revoked.Add(ViewDetail);
        using var denied = await ExecuteGraphQlWithVariablesAsync(host.Client, query, variables, Cancellation, All);
        AssertDenied(denied, "state");
    }

    [Theory]
    [InlineData("percentage: { gte: 0 }", 2)]
    [InlineData("resultsSent: { eq: true }", 1)]
    public async Task NumericFiltersCannotRevealGradesToListOnlyStaff(string criterion, int expected)
    {
        using var database = SqliteTestDatabase.Create();
        await SeedAsync(database);
        await using var app = await StartApiTestServerAsync(database);
        using var client = app.GetTestClient();
        var query = $$"""
            { refTests(first: 10, where: { {{criterion}} }, order: [{ percentage: DESC }]) {
                nodes { id }
            } }
            """;
        using var denied = await ExecuteGraphQlAsync(client, query, Cancellation, ViewList);
        Assert.Empty(GraphQlErrors(denied));
        Assert.Equal(0, denied.RootElement.GetProperty("data").GetProperty("refTests").GetProperty("nodes").GetArrayLength());
        using var allowed = await ExecuteGraphQlAsync(client, query, Cancellation, ViewList, ViewDetail);
        Assert.Empty(GraphQlErrors(allowed));
        Assert.Equal(expected, allowed.RootElement.GetProperty("data").GetProperty("refTests").GetProperty("nodes").GetArrayLength());
    }

    [Theory]
    [InlineData(ViewDetail)]
    [InlineData(ViewDetailQuestions)]
    public async Task BothDetailGrantsSeeTheRecordedDecisionAndPolicyInProjectedLists(string grant)
    {
        using var database = SqliteTestDatabase.Create();
        await SeedAsync(database);
        await using var app = await StartApiTestServerAsync(database);
        using var client = app.GetTestClient();
        using var list = await ExecuteGraphQlAsync(client,
            $$"""{ refTests(first: 10) { nodes { {{Fields}} } } }""", Cancellation, ViewList, grant);
        Assert.Empty(GraphQlErrors(list));
        var rows = list.RootElement.GetProperty("data").GetProperty("refTests").GetProperty("nodes")
            .EnumerateArray().ToDictionary(row => row.GetProperty("scoringOutcome").GetString()!);
        Assert.Equal(4, rows.Count);
        Assert.Equal(75d, rows["PASSED"].GetProperty("percentage").GetDouble());
        Assert.Equal(-25d, rows["FAILED"].GetProperty("percentage").GetDouble());
        Assert.Equal(0d, rows["POLICY_UNKNOWN"].GetProperty("percentage").GetDouble());
        Assert.Equal(JsonValueKind.Null, rows["POLICY_UNKNOWN"].GetProperty("scoringPolicy").ValueKind);
        Assert.Equal(JsonValueKind.Null, rows["UNGRADED"].GetProperty("percentage").ValueKind);
        foreach (var state in new[] { "PASSED", "FAILED", "UNGRADED" })
        {
            var policy = rows[state].GetProperty("scoringPolicy");
            Assert.Equal(75, policy.GetProperty("passingPercentage").GetInt32());
            Assert.Equal(1, policy.GetProperty("correct").GetInt32());
            Assert.Equal(-1, policy.GetProperty("inCorrect").GetInt32());
            Assert.Equal(0, policy.GetProperty("notAnswered").GetInt32());
            Assert.True(policy.GetProperty("negativeScore").GetBoolean());
            Assert.False(policy.GetProperty("penalizeGuessingStrategy").GetBoolean());
            Assert.Equal("OVERRIDE", policy.GetProperty("origin").GetString());
            Assert.Equal(Now, policy.GetProperty("frozenAtUtc").GetDateTime());
            Assert.Equal(1, policy.GetProperty("version").GetInt32());
        }

        // The by-ID root has its own ViewDetail requirement, independent of the field policies.
        foreach (var row in rows.Values)
        {
            using var detail = await ExecuteGraphQlWithVariablesAsync(client,
                $$"""query($id: ID!) { refTest(id: $id) { ... on RefTest { {{Fields}} } } }""",
                new { id = row.GetProperty("id").GetString() }, Cancellation, grant);
            if (grant == ViewDetailQuestions)
                AssertDenied(detail, "refTest");
            else
            {
                Assert.Empty(GraphQlErrors(detail));
                Assert.True(JsonElement.DeepEquals(row, detail.RootElement.GetProperty("data").GetProperty("refTest")));
            }
        }
    }

    [Theory]
    [InlineData("scoringOutcome", "scoringOutcome")]
    [InlineData("hidden: scoringOutcome", "hidden")]
    [InlineData("scoringPolicy { passingPercentage }", "scoringPolicy")]
    [InlineData("hidden: scoringPolicy { origin }", "hidden")]
    public async Task ListOnlyViewersCannotReadScoresEvenWithAliases(string selection, string responseKey)
    {
        using var database = SqliteTestDatabase.Create();
        await SeedAsync(database);
        await using var app = await StartApiTestServerAsync(database);
        using var client = app.GetTestClient();
        using var response = await ExecuteGraphQlAsync(client,
            $$"""{ refTests(first: 1) { nodes { id {{selection}} } } }""", Cancellation, ViewList);
        AssertDenied(response, responseKey);
    }

    [Fact]
    public async Task StaffFieldsCannotBeInferredThroughFiltersSortsOrParticipantSelections()
    {
        await using var provider = BuildApiSchemaProvider();
        var schema = (await provider.GetRequiredService<IRequestExecutorProvider>()
            .GetExecutorAsync(cancellationToken: Cancellation)).Schema;
        foreach (var name in new[] { "RefTestFilterInput", "RefTestSortInput" })
        {
            var input = schema.Types.GetType<InputObjectType>(name);
            Assert.DoesNotContain(input.Fields, f => f.Name is "scoringPolicy" or "scoringOutcome" or "publication"
                or "scorePublishedAtUtc" or "reviewPublishedAtUtc" or "publicationKey" or
                "passed" or "completionId" or "passingPercentage");
        }
        var participant = schema.Types.GetType<ObjectType>("ParticipantRefTest");
        Assert.DoesNotContain(participant.Fields, f => f.Name is "scoringPolicy" or "origin" or "frozenAtUtc"
            or "completionId" or "passed" or "publication" or "publicationPolicy" or "publicationKey"
            or "scorePublishedAtUtc" or "reviewPublishedAtUtc" or "examSessionId" or "publicationCycle");
        Assert.Contains(participant.Fields, f => f.Name == "scoreAvailability");
        Assert.Contains(participant.Fields, f => f.Name == "reviewAvailability");
        Assert.DoesNotContain(schema.Types.GetType<ObjectType>("RefTest").Fields,
            f => f.Name is "completionId" or "passed" or "publicationKey" or "publicationInSession");
        Assert.DoesNotContain(schema.Types.GetType<ObjectType>("StaffRefTestPublication").Fields,
            f => f.Name is "completionId" or "publicationKey" or "completionKey");
        Assert.DoesNotContain(schema.QueryType.Fields, f => f.Name is "node" or "nodes");
    }

    private static void AssertDenied(JsonDocument response, string key) =>
        Assert.Contains(GraphQlErrors(response), error =>
            error.GetProperty("extensions").GetProperty("code").GetString() is "AUTH_NOT_AUTHORIZED" or "AUTH_NOT_AUTHENTICATED"
            && error.GetProperty("path").EnumerateArray().Any(part =>
                part.ValueKind == JsonValueKind.String && part.GetString() == key));

    private static async Task SeedAsync(SqliteTestDatabase database)
    {
        await using var db = database.CreateContext();
        var title = RefTestTitle.Create("Scoring");
        var rules = new ScoringPolicy(new(75, 1, -1, 0, true, false), ScoringOrigin.Override, Now, 1);
        db.Add(title);
        foreach (var points in new int?[] { null, 3, -1, 0 })
        {
            var attempt = RefTest.Create(title.Id, "Test", "Fixture", "test@example.invalid", 1, 30, ["q"],
                false, false, now: Now, scoringPolicy: points == 0 ? null : rules);
            if (points.HasValue)
            {
                attempt.AcceptPrivacyNotice("v1", Now);
                attempt.Start("v1", Now);
                attempt.Complete(0, points.Value, 4, points.Value * 25, [], ["q"], [], now: Now.AddMinutes(1));
            }
            if (points == 3)
                attempt.SendResults(Now.AddMinutes(2));
            db.Add(attempt);
        }
        await db.SaveChangesAsync(Cancellation);
    }
}
