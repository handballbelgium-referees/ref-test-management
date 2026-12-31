using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.EntityFrameworkCore;
using static Handball.Belgium.RefTestManagement.Security.Permissions.RefTests;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionMutationHost;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>Exercise the actual HTTP schema, permission handlers, EF writes, audit and job staging.</summary>
public sealed class ScoringCreationTests
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;
    private const string Session = "createExamSession";
    private const string Standalone = """
        mutation Confirm($input: CreateRefTestsInput!) {
          createRefTests(input: $input) { createRefTestsResult { successfullyCreated failed } }
        }
        """;

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RejectedReviewNeverResolvesATitleDrawsQuestionsOrWrites(bool session)
    {
        await using var host = await StartAsync();
        var input = Draft(session);
        var custom = input["scoringOverride"]!.AsObject();

        async Task Denied(string code, params string[] permissions)
        {
            using var response = await Submit(host, session, input, permissions);
            AssertCode(response, code);
            Assert.Equal(0, host.Draws);
            Assert.Equal(0, host.Published);
            await host.Fixture.AssertEmptyAsync();
        }

        // Even an override equal to the current values requires both cached and live authority.
        custom["passingPercentage"] = 80;
        await Denied("REFTEST_SCORING_FORBIDDEN", Create, CreateExamSession, Approve);
        host.Revoked.Add(ConfigureScoring);
        await Denied("REFTEST_SCORING_FORBIDDEN", All);
        host.Revoked.Clear();

        custom["passingPercentage"] = 101;
        await Denied("REFTEST_SCORING_INVALID", All);
        custom["passingPercentage"] = 70;
        custom["inCorrect"] = 0;
        await Denied("REFTEST_SCORING_INVALID", All);
        custom["penalizeGuessingStrategy"] = true;
        custom["negativeScore"] = true;
        await Denied("REFTEST_SCORING_INVALID", All);
        custom["negativeScore"] = false;
        input.Remove("expectedScoringDefaults");
        await Denied("REFTEST_SCORING_INVALID", All);
        input["expectedScoringDefaults"] = Defaults();
        host.Defaults = new() { PassingPercentage = 90 };
        await Denied("REFTEST_SCORING_STALE", All);
        input.Remove("scoringOverride");
        await Denied("REFTEST_SCORING_STALE", Create, CreateExamSession);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CallerCannotSetTheRewardProvenanceVerdictOrAnIncompleteOverride(bool session)
    {
        await using var host = await StartAsync();
        host.Client.DefaultRequestHeaders.Add("X-Permissions", All);
        const string createSession = """
            mutation Confirm($input: CreateExamSessionInput!) {
              createExamSession(input: $input) { examSessionReceipt { accepted } }
            }
            """;
        foreach (var field in new[] { "correct", "origin", "passed", "notAnswered" })
        {
            var input = Draft(session);
            var custom = input["scoringOverride"]!.AsObject();
            if (field == "notAnswered")
                custom.Remove(field);
            else
                custom[field] = 1;
            using var response = await host.Client.PostAsJsonAsync("/graphql", new
            {
                query = session ? createSession : Standalone,
                variables = new { input }
            }, Cancellation);
            Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.BadRequest);
            using var result = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(Cancellation),
                cancellationToken: Cancellation);
            Assert.NotEmpty(GraphQlErrors(result));
        }
        Assert.Equal(0, host.Draws);
        await host.Fixture.AssertEmptyAsync();
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task OrdinaryCreatorsUseDeploymentRulesWithoutApprovalOrOverrideAuthority(bool session, bool legacy)
    {
        await using var host = await StartAsync();
        host.Defaults = new() { PassingPercentage = 75 };
        var input = Draft(session);
        input.Remove("scoringOverride");
        if (legacy)
            input.Remove("expectedScoringDefaults");
        else
            input["expectedScoringDefaults"]!["passingPercentage"] = 75;
        using var response = await Submit(host, session, input, Create, CreateExamSession);
        Assert.Empty(GraphQlErrors(response));
        await using var db = host.Fixture.CreateDbContext();
        var attempt = await db.RefTests.SingleAsync(Cancellation);
        Assert.Equal(RefTestStatus.PendingApproval, attempt.Status);
        Assert.Equal(ScoringOrigin.Deployment, attempt.ScoringPolicy!.Origin);
        Assert.Equal(75, attempt.ScoringPolicy.Rules.PassingPercentage);
        if (session)
            Assert.Equal(attempt.ScoringPolicy, (await db.ExamSessions.SingleAsync(Cancellation)).Settings.ScoringPolicy);
    }

    [Theory]
    [InlineData(All)]
    [InlineData(Permissions.Superadmin)]
    [InlineData(ConfigureScoring)]
    public async Task StandaloneOverridesAreFrozenAndAuditedWithoutChangingApprovalRules(string permission)
    {
        await using var host = await StartAsync();
        var input = Draft(false);
        var users = input["users"]!.AsArray();
        users.Add(users[0]!.DeepClone());
        using var result = await Submit(host, false, input, Create, permission);
        Assert.Empty(GraphQlErrors(result));
        await using var db = host.Fixture.CreateDbContext();
        var tests = await db.RefTests.ToListAsync(Cancellation);
        Assert.Equal(2, tests.Count);
        var expected = new ScoringPolicy(new(70, 1, -1, 0, false, false), ScoringOrigin.Override, host.Fixture.Now.UtcDateTime, 1);
        Assert.All(tests, t =>
        {
            Assert.Equal(expected, t.ScoringPolicy);
            Assert.Equal(permission == ConfigureScoring ? RefTestStatus.PendingApproval : RefTestStatus.Pending, t.Status);
        });
        var audit = await db.AuditEvents.Where(a => a.Type == "RefTestCreated").ToListAsync(Cancellation);
        Assert.Equal(2, audit.Count);
        Assert.All(audit, a => AssertPolicyAudit(a.Data!, expected));
    }

    [Fact]
    public async Task SessionWithOnlyFailedEntriesRetainsItsReviewOnReplayAdditionAndRecovery()
    {
        await using var host = await StartAsync();
        host.FailInvitation = 1;
        var input = Draft(true);
        using var created = await host.SubmitAsync(Session, input, All);
        var receipt = Receipt(created, Session);
        Assert.Equal(1, receipt.GetProperty("failed").GetInt32());
        var sessionId = Guid.Parse(receipt.GetProperty("sessionId").GetString()!);
        var entryId = Guid.Parse(receipt.GetProperty("rows")[0].GetProperty("entryId").GetString()!);
        var expected = new ScoringPolicy(new(70, 1, -1, 0, false, false), ScoringOrigin.Override, host.Fixture.Now.UtcDateTime, 1);
        await using var db = host.Fixture.CreateDbContext();
        Assert.False(await db.RefTests.AnyAsync(Cancellation));
        Assert.Equal(expected, (await db.ExamSessions.SingleAsync(Cancellation)).Settings.ScoringPolicy);
        var audit = await db.AuditEvents.SingleAsync(a => a.Type == "ExamSessionCreated", Cancellation);
        AssertPolicyAudit(audit.Data!, expected);
        var originalEvents = await db.AuditEvents.CountAsync(Cancellation);

        host.Fixture.Now = host.Fixture.Now.AddHours(1);
        host.Defaults = new() { PassingPercentage = 90 };
        host.Revoked.Add(ConfigureScoring);
        using var denied = await host.SubmitAsync(Session, input, All);
        AssertCode(denied, "REFTEST_SCORING_FORBIDDEN");
        host.Revoked.Clear();
        using var replayed = await host.SubmitAsync(Session, input, All);
        Assert.True(Receipt(replayed, Session).GetProperty("replayed").GetBoolean());
        Assert.Equal(originalEvents, await db.AuditEvents.CountAsync(Cancellation));
        Assert.Equal(1, host.Draws);

        host.Revoked.Add(ConfigureScoring);
        using var added = await host.SubmitAsync("addExamSessionEntries", new
        {
            sessionId, requestId = Guid.NewGuid(), expectedVersion = 1L, rows = new[] { Row() }
        }, Create, Approve, ViewList, ViewExamSession, AddExamSessionEntries);
        Assert.Equal(1, Receipt(added, "addExamSessionEntries").GetProperty("accepted").GetInt32());
        var person = ExamSessionFixture.Participant;
        using var recovered = await host.SubmitAsync("retryExamSessionEntries", new
        {
            sessionId, requestId = Guid.NewGuid(),
            rows = new[] { new { entryId, expectedVersion = 1L, firstName = person.FirstName, lastName = person.LastName, email = person.Email } }
        }, Create, Approve, ViewList, ViewExamSession, RetryExamSessionEntries);
        Assert.Equal(1, Receipt(recovered, "retryExamSessionEntries").GetProperty("accepted").GetInt32());
        var attempts = await db.RefTests.ToListAsync(Cancellation);
        Assert.Equal(2, attempts.Count);
        Assert.All(attempts, t => Assert.Equal(expected, t.ScoringPolicy));
        Assert.Equal(2, await db.Jobs.CountAsync(Cancellation));
        Assert.Equal(3, await db.ExamSessionSubmissions.CountAsync(Cancellation));
        Assert.Equal(1, host.Draws);
    }

    private static void AssertPolicyAudit(string data, ScoringPolicy expected)
    {
        using var document = JsonDocument.Parse(data);
        var policy = document.RootElement.GetProperty("scoringPolicy");
        Assert.Equal(expected, policy.Deserialize<ScoringPolicy>(JsonSerializerOptions.Web));
        Assert.DoesNotContain(ExamSessionFixture.Participant.Email, policy.GetRawText());
        Assert.DoesNotContain("draw-", policy.GetRawText());
    }

    private static void AssertCode(JsonDocument result, string code)
    {
        var error = Assert.Single(GraphQlErrors(result));
        Assert.Equal(code, error.GetProperty("extensions").GetProperty("code").GetString());
        Assert.DoesNotContain(ExamSessionFixture.Participant.Email, result.RootElement.GetRawText());
    }

    private static JsonElement Receipt(JsonDocument result, string operation)
    {
        Assert.Empty(GraphQlErrors(result));
        return result.RootElement.GetProperty("data").GetProperty(operation).GetProperty("examSessionReceipt");
    }

    private static Task<JsonDocument> Submit(ExamSessionMutationHost host, bool session, JsonObject input, params string[] grants) =>
        session ? host.SubmitAsync(Session, input, grants)
            : ExecuteGraphQlWithVariablesAsync(host.Client, Standalone, new { input }, Cancellation, grants);

    private static JsonObject Defaults() => new()
    {
        ["passingPercentage"] = 80, ["correct"] = 1, ["inCorrect"] = -1, ["notAnswered"] = 0,
        ["negativeScore"] = false, ["penalizeGuessingStrategy"] = false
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
            var user = input["rows"]![0]!.AsObject();
            user.Remove("rowKey");
            input["users"] = input["rows"]!.DeepClone();
            input.Remove("rows");
        }
        var custom = Defaults();
        custom.Remove("correct");
        custom["passingPercentage"] = 70;
        input["expectedScoringDefaults"] = Defaults();
        input["scoringOverride"] = custom;
        return input;
    }
}
