using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Microsoft.EntityFrameworkCore;
using static Handball.Belgium.RefTestManagement.Security.Permissions.RefTests;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionMutationHost;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>Exercise the published schema, live grants, creation receipts and persisted snapshots together.</summary>
public sealed class PublicationCreationTests
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;
    private const string Session = "createExamSession";
    private const string Standalone = """
        mutation Confirm($input: CreateRefTestsInput!) {
          createRefTests(input: $input) { createRefTestsResult { successfullyCreated failed } }
        }
        """;
    private const string SessionMutation = """
        mutation Confirm($input: CreateExamSessionInput!) {
          createExamSession(input: $input) { examSessionReceipt { accepted } }
        }
        """;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OnlyLiveCreatorsCanReadScopeSpecificDefaults(bool session)
    {
        await using var host = await StartAsync();
        const string query = """
            query Defaults($inSession: Boolean!) {
              publicationDefaults(inSession: $inSession) { score review revision scoreModes reviewModes }
            }
            """;
        Task<JsonDocument> Read(string grant) =>
            ExecuteGraphQlWithVariablesAsync(host.Client, query, new { inSession = session }, Cancellation, grant);

        using var denied = await Read(ConfigurePublication);
        Assert.NotEmpty(GraphQlErrors(denied));
        host.Revoked.Add(Create);
        using var revoked = await Read(Create);
        Assert.NotEmpty(GraphQlErrors(revoked));
        host.Revoked.Clear();

        using var result = await Read(Create);
        Assert.Empty(GraphQlErrors(result));
        var defaults = result.RootElement.GetProperty("data").GetProperty("publicationDefaults");
        Assert.Equal("IMMEDIATE", defaults.GetProperty("score").GetString());
        Assert.Equal(session ? "SESSION_CLOSE" : "MANUAL", defaults.GetProperty("review").GetString());
        Assert.Equal(1, defaults.GetProperty("revision").GetInt32());
        string[] scores = session ? ["IMMEDIATE", "MANUAL", "SESSION_CLOSE"] : ["IMMEDIATE", "MANUAL"];
        string[] reviews = session ? ["MANUAL", "SESSION_CLOSE"] : ["IMMEDIATE", "MANUAL"];
        Assert.Equal(scores, defaults.GetProperty("scoreModes").EnumerateArray().Select(e => e.GetString()).Order());
        Assert.Equal(reviews, defaults.GetProperty("reviewModes").EnumerateArray().Select(e => e.GetString()).Order());
        await host.Fixture.AssertEmptyAsync();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ForbiddenStaleAndInvalidReviewsFailBeforeAnyWork(bool session)
    {
        await using var host = await StartAsync();
        var input = Draft(session);
        var custom = input["publicationOverride"]!.AsObject();

        async Task Denied(string code, params string[] grants)
        {
            using var result = await Submit(host, session, input, grants);
            AssertCode(result, code);
            Assert.Equal(0, host.Draws);
            Assert.Equal(0, host.Published);
            await host.Fixture.AssertEmptyAsync();
        }

        // Even submitting the default pair explicitly needs the separate live publication grant.
        await Denied("REFTEST_PUBLICATION_FORBIDDEN", Create, CreateExamSession, ConfigureScoring, Approve);
        host.Revoked.Add(ConfigurePublication);
        await Denied("REFTEST_PUBLICATION_FORBIDDEN", All);
        host.Revoked.Clear();
        input.Remove("expectedPublicationDefaults");
        await Denied("REFTEST_PUBLICATION_INVALID", All);
        input["expectedPublicationDefaults"] = Defaults(session);
        input["expectedPublicationDefaults"]!["revision"] = 2;
        await Denied("REFTEST_PUBLICATION_STALE", All);
        input["expectedPublicationDefaults"] = Defaults(session);
        input["expectedPublicationDefaults"]!["score"] = "MANUAL";
        await Denied("REFTEST_PUBLICATION_STALE", All);

        input["expectedPublicationDefaults"] = Defaults(session);
        foreach (var score in Modes)
        foreach (var review in Modes)
        {
            if (new PublicationRules(score.Mode, review.Mode).IsValid(session))
                continue;
            custom["score"] = score.Name;
            custom["review"] = review.Name;
            await Denied("REFTEST_PUBLICATION_INVALID", All);
        }
        input.Remove("publicationOverride");
        input["expectedPublicationDefaults"]!["revision"] = 2;
        await Denied("REFTEST_PUBLICATION_STALE", Create, CreateExamSession);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SchemaRejectsPartialPairsAndClientSuppliedReleaseFacts(bool session)
    {
        await using var host = await StartAsync();
        host.Client.DefaultRequestHeaders.Add("X-Permissions", All);
        foreach (var field in new[] { "score", "review", "revision", "origin", "frozenAtUtc", "trigger", "scorePublishedAtUtc" })
        {
            var input = Draft(session);
            var custom = input["publicationOverride"]!.AsObject();
            if (field is "score" or "review")
                custom.Remove(field);
            else
                custom[field] = 1;
            using var response = await host.Client.PostAsJsonAsync("/graphql", new
            {
                query = session ? SessionMutation : Standalone,
                variables = new { input }
            }, Cancellation);
            Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.BadRequest);
            using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(Cancellation),
                cancellationToken: Cancellation);
            Assert.NotEmpty(GraphQlErrors(document));
        }
        Assert.Equal(0, host.Draws);
        Assert.Equal(0, host.Published);
        await host.Fixture.AssertEmptyAsync();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task OrdinaryCreatorsFreezeDefaultsEvenForOlderClients(bool session, bool legacy)
    {
        await using var host = await StartAsync();
        var input = Draft(session);
        input.Remove("publicationOverride");
        if (legacy)
            input.Remove("expectedPublicationDefaults");
        using var result = await Submit(host, session, input, Create, CreateExamSession);
        Assert.Empty(GraphQlErrors(result));
        await using var db = host.Fixture.CreateDbContext();
        var test = await db.RefTests.SingleAsync(Cancellation);
        var expected = RefTestPublicationDefaults.Freeze(session, host.Fixture.Now.UtcDateTime);
        Assert.Equal(RefTestStatus.PendingApproval, test.Status);
        Assert.Equal(expected, test.PublicationPolicy);
        Assert.Null(test.PublicationKey);
        Assert.Null(test.PublicationState);
        if (session)
            Assert.Equal(expected, (await db.ExamSessions.SingleAsync(Cancellation)).Settings.PublicationPolicy);
        test.Approve(host.Fixture.Now.AddHours(1).UtcDateTime);
        Assert.Equal(expected, test.PublicationPolicy);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EverySupportedPairIsFrozenForAllChildrenWithoutGrantingApproval(bool session)
    {
        await using var host = await StartAsync();
        var pairs = 0;
        foreach (var score in Modes)
        foreach (var review in Modes)
        {
            var rules = new PublicationRules(score.Mode, review.Mode);
            if (!rules.IsValid(session))
                continue;
            var input = Draft(session);
            input["publicationOverride"] = new JsonObject { ["score"] = score.Name, ["review"] = review.Name };
            input["title"]!["name"] = $"Scope {++pairs}";
            if (session)
                input["rows"]!.AsArray().Add(JsonSerializer.SerializeToNode(Row()));
            else
                input["users"]!.AsArray().Add(input["users"]![0]!.DeepClone());
            using var result = await Submit(host, session, input, Create, CreateExamSession, ConfigurePublication);
            Assert.Empty(GraphQlErrors(result));

            var policy = new PublicationPolicy(rules, session, PublicationOrigin.Override, host.Fixture.Now.UtcDateTime, 1);
            await using var db = host.Fixture.CreateDbContext();
            var children = await db.RefTests.ToListAsync(Cancellation);
            Assert.Equal(2 * pairs, children.Count);
            var current = children.Where(t => t.PublicationPolicy == policy).ToList();
            Assert.Equal(2, current.Count);
            Assert.All(current, t =>
            {
                Assert.Equal(RefTestStatus.PendingApproval, t.Status);
                Assert.Null(t.PublicationKey);
                Assert.Null(t.ScorePublishedAtUtc);
                Assert.Null(t.ReviewPublishedAtUtc);
            });
            var events = await db.AuditEvents.Where(e => e.Type == "RefTestCreated").ToListAsync(Cancellation);
            Assert.Equal(2, events.Count(e => AuditPolicy(e.Data!) == policy));
        }
        Assert.Equal(session ? 6 : 3, pairs);
    }

    [Fact]
    public async Task FailedOnlySessionRechecksReplayThenInheritsSettingsOnAdditionAndRetry()
    {
        await using var host = await StartAsync();
        host.FailInvitation = 1;
        var input = Draft(true);
        input["publicationOverride"]!["score"] = "MANUAL";
        using var created = await host.SubmitAsync(Session, input, All);
        var receipt = Receipt(created, Session);
        Assert.Equal(1, receipt.GetProperty("failed").GetInt32());
        var sessionId = Guid.Parse(receipt.GetProperty("sessionId").GetString()!);
        var entryId = Guid.Parse(receipt.GetProperty("rows")[0].GetProperty("entryId").GetString()!);
        var policy = new PublicationPolicy(new(PublicationMode.Manual, PublicationMode.SessionClose),
            true, PublicationOrigin.Override, host.Fixture.Now.UtcDateTime, 1);
        await using var db = host.Fixture.CreateDbContext();
        Assert.False(await db.RefTests.AnyAsync(Cancellation));
        Assert.Equal(policy, (await db.ExamSessions.SingleAsync(Cancellation)).Settings.PublicationPolicy);
        var audit = await db.AuditEvents.SingleAsync(e => e.Type == "ExamSessionCreated", Cancellation);
        Assert.Equal(policy, AuditPolicy(audit.Data!));
        var events = await db.AuditEvents.CountAsync(Cancellation);

        host.Fixture.Now = host.Fixture.Now.AddHours(1);
        host.Revoked.Add(ConfigurePublication);
        using var denied = await host.SubmitAsync(Session, input, All);
        AssertCode(denied, "REFTEST_PUBLICATION_FORBIDDEN");
        var stripped = input.DeepClone().AsObject();
        stripped.Remove("publicationOverride");
        using var omitted = await host.SubmitAsync(Session, stripped, Create, CreateExamSession);
        AssertCode(omitted, "REFTEST_PUBLICATION_FORBIDDEN");
        host.Revoked.Clear();

        // A genuine receipt predates the new review and must keep the original snapshot.
        input["expectedPublicationDefaults"]!["revision"] = 2;
        using var replayed = await host.SubmitAsync(Session, input, All);
        Assert.True(Receipt(replayed, Session).GetProperty("replayed").GetBoolean());
        Assert.Equal(events, await db.AuditEvents.CountAsync(Cancellation));
        Assert.False(await db.Jobs.AnyAsync(Cancellation));
        Assert.Equal(1, host.Draws);

        host.Revoked.Add(ConfigurePublication);
        using var added = await host.SubmitAsync("addExamSessionEntries", new
        {
            sessionId, requestId = Guid.NewGuid(), expectedVersion = 1L, rows = new[] { Row() }
        }, Create, Approve, ViewList, ViewExamSession, AddExamSessionEntries);
        Assert.Equal(1, Receipt(added, "addExamSessionEntries").GetProperty("accepted").GetInt32());
        var person = ExamSessionFixture.Participant;
        using var retry = await host.SubmitAsync("retryExamSessionEntries", new
        {
            sessionId, requestId = Guid.NewGuid(),
            rows = new[] { new { entryId, expectedVersion = 1L, firstName = person.FirstName, lastName = person.LastName, email = person.Email } }
        }, Create, Approve, ViewList, ViewExamSession, RetryExamSessionEntries);
        Assert.Equal(1, Receipt(retry, "retryExamSessionEntries").GetProperty("accepted").GetInt32());
        var tests = await db.RefTests.ToListAsync(Cancellation);
        Assert.Equal(2, tests.Count);
        Assert.All(tests, t => Assert.Equal(policy, t.PublicationPolicy));
        Assert.Equal(2, await db.Jobs.CountAsync(Cancellation));
        Assert.Equal(3, await db.ExamSessionSubmissions.CountAsync(Cancellation));
        Assert.Equal(1, host.Draws);
    }

    private static readonly (PublicationMode Mode, string Name)[] Modes =
    [
        (PublicationMode.Immediate, "IMMEDIATE"),
        (PublicationMode.Manual, "MANUAL"),
        (PublicationMode.SessionClose, "SESSION_CLOSE")
    ];

    private static PublicationPolicy? AuditPolicy(string data)
    {
        using var document = JsonDocument.Parse(data);
        var policy = document.RootElement.GetProperty("publicationPolicy");
        Assert.DoesNotContain(ExamSessionFixture.Participant.Email, policy.GetRawText());
        return policy.Deserialize<PublicationPolicy>(JsonSerializerOptions.Web);
    }

    private static JsonElement Receipt(JsonDocument result, string operation)
    {
        Assert.Empty(GraphQlErrors(result));
        return result.RootElement.GetProperty("data").GetProperty(operation).GetProperty("examSessionReceipt");
    }

    private static void AssertCode(JsonDocument result, string code)
    {
        var error = Assert.Single(GraphQlErrors(result));
        Assert.Equal(code, error.GetProperty("extensions").GetProperty("code").GetString());
        Assert.DoesNotContain(ExamSessionFixture.Participant.Email, result.RootElement.GetRawText());
    }

    private static Task<JsonDocument> Submit(ExamSessionMutationHost host, bool session, JsonObject input, params string[] grants) =>
        session ? host.SubmitAsync(Session, input, grants)
            : ExecuteGraphQlWithVariablesAsync(host.Client, Standalone, new { input }, Cancellation, grants);

    private static JsonObject Defaults(bool session) => new()
    {
        ["score"] = "IMMEDIATE", ["review"] = session ? "SESSION_CLOSE" : "MANUAL", ["revision"] = 1
    };

    private static JsonObject Draft(bool session)
    {
        var input = JsonSerializer.SerializeToNode(CreateInput())!.AsObject();
        if (!session)
        {
            input.Remove("requestId");
            input.Remove("name");
            input.Remove("selection");
            input["randomQuestionsForEachUser"] = false;
            input["rows"]![0]!.AsObject().Remove("rowKey");
            input["users"] = input["rows"]!.DeepClone();
            input.Remove("rows");
        }
        input["expectedPublicationDefaults"] = Defaults(session);
        var custom = Defaults(session);
        custom.Remove("revision");
        input["publicationOverride"] = custom;
        return input;
    }
}
