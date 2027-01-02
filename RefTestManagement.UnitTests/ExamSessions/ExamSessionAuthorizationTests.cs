using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate.Execution;
using HotChocolate.Types;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionDomainTests;
using static Handball.Belgium.RefTestManagement.Security.Permissions.RefTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ExamSessionAuthorizationTests
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;

    [Fact]
    public async Task Publication_reads_check_live_group_grants_and_count_off_page_completions()
    {
        await using var host = await ExamSessionMutationHost.StartAsync();
        var now = new DateTime(2031, 2, 1, 12, 0, 0, DateTimeKind.Utc);
        host.Fixture.Now = now;
        var command = ExamSessionFixture.Create(21);
        var created = await host.Fixture.Handler().HandleAsync(command with
        {
            Setup = command.Setup with { SendAutomatedInvitations = false }
        }, Cancellation);
        await using (var db = host.Fixture.CreateDbContext())
        {
            var session = await db.ExamSessions.SingleAsync(Cancellation);
            session.LockRoster(now);
            var rows = await db.RefTests.ToDictionaryAsync(t => t.ExamSessionEntryId!.Value, Cancellation);
            var later = rows[created.Rows[1].EntryId];
            later.ReplaceSchedule(new RefTestSchedule(InvitationMode.Disabled, null, now, now.AddDays(10), "UTC"));
            foreach (var row in new[] { created.Rows[2], created.Rows[^1] })
            {
                var test = rows[row.EntryId];
                test.AcceptPrivacyNotice("v1", now);
                test.Start("v1", now);
                test.Complete(0, 0, 1, 0, [], [], [], now: now.AddMinutes(1));
                test.ApplyPublication(new(test.CompletionId!.Value,
                    new PublicationStamp(now.AddMinutes(1), PublicationTrigger.Completion, session.PublicationCycle)));
            }
            var withdrawn = rows[created.Rows[2].EntryId];
            withdrawn.Anonymize(now.AddMinutes(2));
            (await db.ExamSessionEntries.SingleAsync(e => e.Id == withdrawn.ExamSessionEntryId, Cancellation))
                .Exclude(ExamEntryDisposition.Withdrawn, now.AddMinutes(2));
            session.TouchPublication(now.AddMinutes(2));
            await db.SaveChangesAsync(Cancellation);
        }
        host.Fixture.Now = now.AddHours(1);
        var query = $$"""
            { examSession(id: "{{created.SessionId}}") {
                roster(first: 1) { nodes { refTestId } }
                state: publication {
                  policy { score review revision } cycle latestStartBeforeUtc closedAtUtc nextCheckUtc
                  answerKeyExposed completedCount scoresPublished reviewsPublished runningCount closeBlock
                }
            } }
            """;
        string[] grants = [ViewList, ViewExamSession, ViewDetail];
        using var allowed = await ExecuteGraphQlAsync(host.Client, query, Cancellation, grants);
        Assert.Empty(GraphQlErrors(allowed));
        var result = allowed.RootElement.GetProperty("data").GetProperty("examSession");
        var state = result.GetProperty("state");
        Assert.Equal(1, state.GetProperty("completedCount").GetInt32());
        Assert.Equal(1, state.GetProperty("scoresPublished").GetInt32());
        Assert.Equal(0, state.GetProperty("reviewsPublished").GetInt32());
        Assert.Equal(now.AddDays(10), state.GetProperty("latestStartBeforeUtc").GetDateTime());
        Assert.Equal("AWAITING_START_DEADLINES", state.GetProperty("closeBlock").GetString());
        Assert.Equal("SESSION_CLOSE", state.GetProperty("policy").GetProperty("review").GetString());

        var id = result.GetProperty("roster").GetProperty("nodes")[0].GetProperty("refTestId").GetString();
        const string child = """
            query($id: ID!) { refTest(id: $id) { ... on RefTest {
                state: publication { examSessionId cycle scoreBlock reviewBlock }
            } } }
            """;
        using var detail = await ExecuteGraphQlWithVariablesAsync(host.Client, child, new { id }, Cancellation, grants);
        Assert.Empty(GraphQlErrors(detail));
        var publication = detail.RootElement.GetProperty("data").GetProperty("refTest").GetProperty("state");
        Assert.Equal(created.SessionId, Guid.Parse(publication.GetProperty("examSessionId").GetString()!));
        Assert.Equal("INCOMPLETE", publication.GetProperty("scoreBlock").GetString());

        foreach (var revoked in grants)
        {
            host.Revoked.Add(revoked);
            using var denied = await ExecuteGraphQlAsync(host.Client, query, Cancellation, All);
            AssertDenied(denied, "state");
            using var deniedDetail = await ExecuteGraphQlWithVariablesAsync(host.Client, child, new { id }, Cancellation, All);
            AssertDenied(deniedDetail, "state");
            host.Revoked.Clear();
        }
    }

    [Fact]
    public async Task Directory_and_detail_require_their_own_permission_and_list_access_before_reading()
    {
        using var database = SqliteTestDatabase.Create();
        var id = await SeedAsync(database);
        var reads = new QueryProbe();
        await using var app = await StartApiTestServerAsync(database, reads);
        using var client = app.GetTestClient();
        const string directory = "query { staff: examSessions { nodes { id name } } }";
        var detail = $$"""query { staff: examSession(id: "{{id}}") { id name } }""";

        foreach (var (query, required, other) in new[]
                 {
                     (directory, ViewExamSessions, ViewExamSession),
                     (detail, ViewExamSession, ViewExamSessions)
                 })
        {
            string[][] insufficient = [[], [Permissions.Questions.View], [ViewList], [required], [ViewList, other, ViewDetail]];
            foreach (var permissions in insufficient)
            {
                reads.Reset();
                using var denied = await ExecuteGraphQlAsync(client, query, Cancellation, permissions);
                AssertDenied(denied, "staff");
                Assert.Equal(0, reads.Commands);
            }

            string[][] authorized = [[ViewList, required], [All], [Permissions.Superadmin]];
            foreach (var permissions in authorized)
            {
                using var allowed = await ExecuteGraphQlAsync(client, query, Cancellation, permissions);
                Assert.Empty(GraphQlErrors(allowed));
                var data = allowed.RootElement.GetProperty("data").GetProperty("staff");
                var session = query == directory ? Assert.Single(data.GetProperty("nodes").EnumerateArray()) : data;
                Assert.Equal(id, Guid.Parse(session.GetProperty("id").GetString()!));
            }
        }
    }

    [Fact]
    public async Task List_access_uses_only_operational_projections_and_cannot_bypass_field_policies_with_aliases()
    {
        using var database = SqliteTestDatabase.Create();
        var id = await SeedAsync(database);
        var reads = new QueryProbe();
        await using var app = await StartApiTestServerAsync(database, reads);
        using var client = app.GetTestClient();
        var operational = $$"""
            query {
              examSession(id: "{{id}}") {
                settings {
                  numberOfQuestions selection schedule { mode opensAtUtc startBeforeUtc }
                  scoringPolicy { passingPercentage correct inCorrect notAnswered negativeScore penalizeGuessingStrategy }
                }
                roster(first: 3) {
                  nodes { status excluded isScheduleOverride invitationSent schedule { timeZoneId } }
                  summary { completed uncreatedCount excludedCount deliveredCount }
                }
              }
            }
            """;
        using var allowed = await ExecuteGraphQlAsync(client, operational, Cancellation, ViewList, ViewExamSession);
        Assert.Empty(GraphQlErrors(allowed));
        Assert.Equal(70, allowed.RootElement.GetProperty("data").GetProperty("examSession")
            .GetProperty("settings").GetProperty("scoringPolicy").GetProperty("passingPercentage").GetInt32());
        var roster = allowed.RootElement.GetProperty("data").GetProperty("examSession").GetProperty("roster");
        Assert.Equal(3, roster.GetProperty("nodes").GetArrayLength());
        Assert.Equal(5, roster.GetProperty("summary").GetProperty("completed").GetInt32());
        Assert.Equal(0, roster.GetProperty("summary").GetProperty("deliveredCount").GetInt32());
        Assert.Equal(3, reads.Commands);
        Assert.False(reads.ReadScores);

        foreach (var field in new[]
                 {
                     "nodes { hidden: percentage }", "nodes { hidden: questionScore }",
                     "edges { node { hidden: percentage } }",
                     "nodes { hidden: scoringOutcome }", "nodes { hidden: passingPercentage }",
                     "edges { node { hidden: scoringOutcome } }", "edges { node { hidden: passingPercentage } }",
                     "nodes { hidden: answerScore }", "nodes { hidden: answerTotal }",
                     "summary { hidden: gradedCount }", "summary { hidden: meanPercentage }",
                     "summary { hidden: withdrawnCount }", "summary { hidden: anonymizedCount }"
                 })
        {
            var query = $$"""
                query { sitting: examSession(id: "{{id}}") { page: roster(first: 1) { {{field}} } } }
                """;
            using var denied = await ExecuteGraphQlAsync(client, query, Cancellation, ViewList, ViewExamSession);
            AssertDenied(denied, "hidden");
            Assert.False(reads.ReadScores);
        }

        string[][] authorized = [[ViewList, ViewExamSession, ViewDetail], [ViewList, ViewExamSession, ViewDetailQuestions],
            [All], [Permissions.Superadmin]];
        foreach (var permissions in authorized)
        {
            foreach (var size in new[] { 1, 5 })
            {
                reads.Reset();
                var query = $$"""
                    query {
                      examSession(id: "{{id}}") {
                        roster(first: {{size}}) {
                          nodes { score: percentage questionScore answerScore answerTotal scoringOutcome passingPercentage }
                          summary { gradedCount meanPercentage withdrawnCount anonymizedCount }
                        }
                      }
                    }
                    """;
                using var result = await ExecuteGraphQlAsync(client, query, Cancellation, permissions);
                Assert.Empty(GraphQlErrors(result));
                var page = result.RootElement.GetProperty("data").GetProperty("examSession").GetProperty("roster");
                Assert.Equal(size, page.GetProperty("nodes").GetArrayLength());
                Assert.Equal(73.5, page.GetProperty("nodes")[0].GetProperty("score").GetDouble());
                // Session adoption is prospective. Its 70% default cannot grade these older attempts.
                Assert.Equal("POLICY_UNKNOWN", page.GetProperty("nodes")[0].GetProperty("scoringOutcome").GetString());
                Assert.Equal(JsonValueKind.Null, page.GetProperty("nodes")[0].GetProperty("passingPercentage").ValueKind);
                var summary = page.GetProperty("summary");
                Assert.Equal(5, summary.GetProperty("gradedCount").GetInt32());
                Assert.Equal(73.5, summary.GetProperty("meanPercentage").GetDouble());
                Assert.True(reads.ReadScores);
                // One session lookup, one aggregate and one bounded page, independent of page size.
                Assert.Equal(3, reads.Commands);
            }
        }
    }

    [Fact]
    public async Task Viewing_results_does_not_grant_access_to_question_selections()
    {
        using var database = SqliteTestDatabase.Create();
        var id = await SeedAsync(database);
        await using var app = await StartApiTestServerAsync(database);
        using var client = app.GetTestClient();
        foreach (var field in new[] { "sharedQuestionIds", "specificQuestionNumbers" })
        {
            var query = $$"""query { examSession(id: "{{id}}") { settings { hidden: {{field}} } } }""";
            using var denied = await ExecuteGraphQlAsync(client, query, Cancellation, ViewList, ViewExamSession, ViewDetail);
            AssertDenied(denied, "hidden");
            using var allowed = await ExecuteGraphQlAsync(client, query, Cancellation, ViewList, ViewExamSession, ViewDetailQuestions);
            Assert.Empty(GraphQlErrors(allowed));
            Assert.Equal(1, allowed.RootElement.GetProperty("data").GetProperty("examSession")
                .GetProperty("settings").GetProperty("hidden").GetArrayLength());
        }
    }

    [Fact]
    public async Task No_filter_order_or_group_arguments_can_be_used_to_infer_protected_data()
    {
        using var database = SqliteTestDatabase.Create();
        var reads = new QueryProbe();
        await using var app = await StartApiTestServerAsync(database, reads);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Add("X-Permissions", new[] { ViewList, ViewExamSession, ViewExamSessions });
        foreach (var argument in new[] { "where: { percentage: { gt: 0 } }", "order: [{ percentage: ASC }]", "groupBy: [PERCENTAGE]",
                     "where: { scoringOutcome: { eq: PASSED } }", "order: [{ passingPercentage: ASC }]", "groupBy: [SCORING_OUTCOME]" })
        {
            foreach (var query in new[]
                     {
                         $$"""query { alias: examSessions({{argument}}) { totalCount } }""",
                         $$"""query { examSession(id: "{{Guid.NewGuid()}}") { alias: roster({{argument}}) { totalCount } } }"""
                     })
            {
                // Invalid GraphQL documents may be returned as HTTP 400 depending on content negotiation.
                using var response = await client.PostAsJsonAsync("/graphql", new { query }, Cancellation);
                Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.BadRequest);
                using var result = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(Cancellation),
                    cancellationToken: Cancellation);
                Assert.NotEmpty(GraphQlErrors(result));
                Assert.False(result.RootElement.TryGetProperty("data", out var data) && data.ValueKind != JsonValueKind.Null);
            }
        }
        Assert.Equal(0, reads.Commands);
    }

    [Fact]
    public async Task Editability_requires_existing_staff_permissions_and_rejects_linked_pending_tests()
    {
        using var database = SqliteTestDatabase.Create();
        var id = await SeedAsync(database, completed: false);
        await using var app = await StartApiTestServerAsync(database);
        using var client = app.GetTestClient();
        var query = $$"""
            query { examSession(id: "{{id}}") { roster { nodes { refTestId } } } }
            """;
        using var roster = await ExecuteGraphQlAsync(client, query, Cancellation, ViewList, ViewExamSession);
        Assert.Empty(GraphQlErrors(roster));
        var linked = roster.RootElement.GetProperty("data").GetProperty("examSession")
            .GetProperty("roster").GetProperty("nodes")[0].GetProperty("refTestId").GetString();
        Assert.NotNull(linked);
        const string list = "query { refTests { nodes { id editable: canEditParticipantDetails } } }";
        string[][] insufficient = [[ViewList, ViewDetail], [ViewList, UpdateDetails], [ViewList, ViewExamSession]];
        foreach (var permissions in insufficient)
        {
            using var denied = await ExecuteGraphQlAsync(client, list, Cancellation, permissions);
            AssertDenied(denied, "editable");
        }

        using var result = await ExecuteGraphQlAsync(client, list, Cancellation, ViewList, ViewDetail, UpdateDetails);
        Assert.Empty(GraphQlErrors(result));
        var rows = result.RootElement.GetProperty("data").GetProperty("refTests").GetProperty("nodes");
        Assert.Equal(2, rows.GetArrayLength());
        foreach (var row in rows.EnumerateArray())
        {
            var refTestId = row.GetProperty("id").GetString();
            var expected = refTestId != linked;
            Assert.Equal(expected, row.GetProperty("editable").GetBoolean());
            using var detail = await ExecuteGraphQlWithVariablesAsync(client,
                "query($id: ID!) { refTest(id: $id) { ... on RefTest { canEditParticipantDetails } } }",
                new { id = refTestId }, Cancellation, ViewDetail, UpdateDetails);
            Assert.Empty(GraphQlErrors(detail));
            Assert.Equal(expected, detail.RootElement.GetProperty("data").GetProperty("refTest")
                .GetProperty("canEditParticipantDetails").GetBoolean());
        }
        Assert.Single(rows.EnumerateArray(), row => row.GetProperty("id").GetString() == linked);
    }

    [Fact]
    public async Task Staff_schedule_fields_respect_scope_and_project_keys_even_for_a_dates_only_list()
    {
        using var database = SqliteTestDatabase.Create();
        var id = await SeedAsync(database, completed: false);
        var reads = new QueryProbe();
        await using var app = await StartApiTestServerAsync(database, reads);
        using var client = app.GetTestClient();
        const string dates = """
            { refTests { nodes {
                schedule { mode invitationAtUtc opensAtUtc startBeforeUtc timeZoneId validitySeconds }
            } } }
            """;
        using var calendar = await ExecuteGraphQlAsync(client, dates, Cancellation, ViewList);
        Assert.Empty(GraphQlErrors(calendar));
        var attempts = calendar.RootElement.GetProperty("data").GetProperty("refTests").GetProperty("nodes");
        Assert.Equal(2, attempts.GetArrayLength());
        foreach (var row in attempts.EnumerateArray())
        {
            var window = row.GetProperty("schedule");
            Assert.Equal("DISABLED", window.GetProperty("mode").GetString());
            Assert.Equal("UTC", window.GetProperty("timeZoneId").GetString());
            Assert.Equal(window.GetProperty("opensAtUtc").GetDateTimeOffset().AddDays(7),
                window.GetProperty("startBeforeUtc").GetDateTimeOffset());
        }
        Assert.Equal(2, reads.Commands);
        Assert.False(reads.ReadScores);

        const string edit = "{ refTests { nodes { id version invitationSent allowed: canReschedule } } }";
        var session = $$"""{ examSession(id: "{{id}}") { allowed: canReschedule } }""";
        using var noIndividual = await ExecuteGraphQlAsync(client, edit, Cancellation, ViewList, ViewDetail,
            RescheduleExamSession, UpdateConfiguration);
        AssertDenied(noIndividual, "allowed");
        using var noSession = await ExecuteGraphQlAsync(client, session, Cancellation, ViewList, ViewExamSession,
            Reschedule, CreateExamSession);
        AssertDenied(noSession, "allowed");

        foreach (var locked in new[] { false, true })
        {
            if (locked)
            {
                await using var context = database.CreateContext();
                (await context.ExamSessions.SingleAsync(Cancellation)).LockRoster(DateTime.UtcNow);
                await context.SaveChangesAsync(Cancellation);
            }
            using var shared = await ExecuteGraphQlAsync(client, session, Cancellation, ViewList, ViewExamSession,
                RescheduleExamSession);
            Assert.Empty(GraphQlErrors(shared));
            Assert.Equal(!locked, shared.RootElement.GetProperty("data").GetProperty("examSession")
                .GetProperty("allowed").GetBoolean());
            using var result = await ExecuteGraphQlAsync(client, edit, Cancellation, ViewList, ViewDetail, Reschedule);
            Assert.Empty(GraphQlErrors(result));
            var rows = result.RootElement.GetProperty("data").GetProperty("refTests").GetProperty("nodes");
            Assert.Equal(locked ? 2 : 1, rows.EnumerateArray().Count(r => r.GetProperty("allowed").GetBoolean()));
            foreach (var row in rows.EnumerateArray())
            {
                using var detail = await ExecuteGraphQlWithVariablesAsync(client, """
                    query($id: ID!) { refTest(id: $id) { ... on RefTest {
                      version invitationSent canReschedule schedule { opensAtUtc }
                    } } }
                    """, new { id = row.GetProperty("id").GetString() }, Cancellation, ViewDetail, Reschedule);
                Assert.Empty(GraphQlErrors(detail));
                var test = detail.RootElement.GetProperty("data").GetProperty("refTest");
                Assert.True(test.GetProperty("version").GetInt64() > 0);
                Assert.Equal(row.GetProperty("version").GetInt64(), test.GetProperty("version").GetInt64());
                Assert.Equal(row.GetProperty("allowed").GetBoolean(), test.GetProperty("canReschedule").GetBoolean());
                Assert.False(test.GetProperty("invitationSent").GetBoolean());
            }
        }
    }

    [Fact]
    public async Task Valid_invitation_and_session_credentials_do_not_authorize_staff_queries()
    {
        using var fixture = new ExamSessionFixture();
        var invitation = Assert.Single(await SessionStartFixture.SeedAsync(fixture, 1));
        await using var context = fixture.CreateDbContext();
        var id = (await context.ExamSessions.SingleAsync(Cancellation)).Id;
        var protection = new EphemeralDataProtectionProvider();
        var tokens = new RefTestSessionTokenService(protection, fixture);
        var session = tokens.Create(await context.RefTests.SingleAsync(Cancellation));
        await using var app = await StartApiTestServerAsync(fixture, services =>
        {
            services.AddSingleton<TimeProvider>(fixture);
            services.AddSingleton(new RefTestExpirationConfiguration());
            services.AddSingleton<IRefTestSessionTokenService>(tokens);
            services.AddScoped(_ => fixture.CreateDbContext());
            services.AddScoped<IJobEnqueueService>(sp => new JobEnqueueService(
                sp.GetRequiredService<RefTestManagementContext>(), new RefTestInvitationTokenProtection(protection),
                NullLogger<JobEnqueueService>.Instance, fixture));
        });
        using var client = app.GetTestClient();
        foreach (var token in new[] { invitation, session })
        {
            const string participant = "mine: refTestByToken(token: $token) { __typename }";
            using var valid = await ExecuteGraphQlWithVariablesAsync(client,
                "query($token: String!) { " + participant + " }", new { token }, Cancellation);
            Assert.Empty(GraphQlErrors(valid));
            Assert.Equal("ParticipantRefTest", valid.RootElement.GetProperty("data").GetProperty("mine")
                .GetProperty("__typename").GetString());

            foreach (var field in new[] { "examSessions { totalCount }", $$"""examSession(id: "{{id}}") { name }""" })
            {
                var query = $$"""query($token: String!) { {{participant}} staff: {{field}} }""";
                using var denied = await ExecuteGraphQlWithVariablesAsync(client, query, new { token }, Cancellation);
                AssertDenied(denied, "staff");
            }
        }
    }

    [Fact]
    public async Task Session_data_is_absent_from_public_credentials_nodes_and_subscriptions()
    {
        await using var provider = BuildApiSchemaProvider();
        var schema = (await provider.GetRequiredService<IRequestExecutorProvider>()
            .GetExecutorAsync(cancellationToken: Cancellation)).Schema;
        Assert.DoesNotContain(schema.QueryType.Fields, field => field.Name is "node" or "nodes");
        foreach (var name in new[] { "ExamSession", "ExamSessionListItem", "ExamSessionRosterEntry", "ExamSessionSummary" })
        {
            var type = schema.Types.GetType<ObjectType>(name);
            Assert.DoesNotContain(type.Implements, implemented => implemented.Name == "Node");
            Assert.DoesNotContain(type.Fields, field => field.Name is
                "token" or "protectedMatch" or "emailLookupKey" or "rowKey" or "creationRequestId" or "canViewResults"
                or "completionId" or "passed" or "includeResults" or "policy");
        }

        var view = schema.Types.GetType<ObjectType>("ExamSessionListItem");
        Assert.DoesNotContain(view.Fields, field => field.Name is "roster" or "summary" or "settings" or "publication");
        var participant = schema.Types.GetType<ObjectType>("ParticipantRefTest");
        Assert.DoesNotContain(participant.Fields, field => field.Name == "canEditParticipantDetails");
        foreach (var type in new[] { participant, schema.Types.GetType<ObjectType>("RefTest"), schema.SubscriptionType! })
        {
            Assert.DoesNotContain(type.Fields, field =>
                field.Name.Contains("examSession", StringComparison.OrdinalIgnoreCase) ||
                field.Type.ToString()!.Contains("ExamSession", StringComparison.Ordinal));
        }
    }

    [Fact]
    public async Task First_start_between_header_and_roster_requires_a_refresh_instead_of_showing_an_open_roster()
    {
        using var database = SqliteTestDatabase.Create();
        var id = await SeedAsync(database, completed: false);
        await using var app = await StartApiTestServerAsync(database, new StartBeforeRoster(database));
        using var client = app.GetTestClient();
        var query = $$"""
            { examSession(id: "{{id}}") {
                rosterLockedAtUtc
                roster { summary { inProgress } nodes { status } }
            } }
            """;
        using var changed = await ExecuteGraphQlAsync(client, query, Cancellation, ViewList, ViewExamSession);
        Assert.Contains(GraphQlErrors(changed), e =>
            e.GetProperty("extensions").GetProperty("code").GetString() == "EXAM_SESSION_CHANGED");
        Assert.Equal(JsonValueKind.Null, changed.RootElement.GetProperty("data").GetProperty("examSession").ValueKind);

        using var refreshed = await ExecuteGraphQlAsync(client, query, Cancellation, ViewList, ViewExamSession);
        Assert.Empty(GraphQlErrors(refreshed));
        var session = refreshed.RootElement.GetProperty("data").GetProperty("examSession");
        Assert.NotNull(session.GetProperty("rosterLockedAtUtc").GetString());
        var page = session.GetProperty("roster");
        Assert.Equal(1, page.GetProperty("summary").GetProperty("inProgress").GetInt32());
        Assert.Equal("IN_PROGRESS", page.GetProperty("nodes")[0].GetProperty("status").GetString());
    }

    private sealed class StartBeforeRoster(SqliteTestDatabase database) : DbTransactionInterceptor
    {
        private bool _started;

        public override async ValueTask<InterceptionResult<DbTransaction>> TransactionStartingAsync(
            DbConnection connection, TransactionStartingEventData eventData, InterceptionResult<DbTransaction> result,
            CancellationToken cancellationToken = default)
        {
            if (!_started)
            {
                _started = true;
                await using var writer = database.CreateContext();
                var now = DateTime.UtcNow;
                var attempt = await writer.RefTests.SingleAsync(t => t.ExamSessionEntryId != null, cancellationToken);
                attempt.AcceptPrivacyNotice("v1", now);
                attempt.Start("v1", now);
                (await writer.ExamSessions.SingleAsync(cancellationToken)).LockRoster(now);
                await writer.SaveChangesAsync(cancellationToken);
            }
            return result;
        }
    }

    [Theory]
    [InlineData("createExamSession", CreateExamSession)]
    [InlineData("addExamSessionEntries", AddExamSessionEntries)]
    [InlineData("retryExamSessionEntries", RetryExamSessionEntries)]
    public async Task Staff_commands_require_all_cached_and_live_grants_even_on_replay(string operation, string permission)
    {
        await using var host = await ExamSessionMutationHost.StartAsync();
        var input = await CommandInputAsync(host, operation);
        string[] required = permission == CreateExamSession
            ? [permission, Create]
            : [permission, Create, ViewList, ViewExamSession];

        async Task DeniedAsync(params string[] permissions)
        {
            using var response = await host.SubmitAsync(operation, input, permissions);
            AssertDenied(response, operation);
            Assert.False(response.RootElement.TryGetProperty("data", out var data) && data.ValueKind != JsonValueKind.Null
                && data.GetProperty(operation).ValueKind != JsonValueKind.Null);
        }

        var baseline = await WriteCountsAsync(host.Fixture);
        await DeniedAsync();
        await DeniedAsync(Permissions.Questions.View, ViewExamSessions, ViewList, Approve);
        foreach (var missing in required)
        {
            await DeniedAsync(required.Where(grant => grant != missing).ToArray());
            host.Revoked.Add(missing);
            await DeniedAsync(required);
            host.Revoked.Clear();
        }
        Assert.Equal(baseline, await WriteCountsAsync(host.Fixture));

        using var created = await host.SubmitAsync(operation, input, required);
        Assert.Empty(GraphQlErrors(created));
        var receipt = created.RootElement.GetProperty("data").GetProperty(operation).GetProperty("examSessionReceipt");
        Assert.Equal(1, receipt.GetProperty("accepted").GetInt32());
        Assert.False(receipt.GetProperty("replayed").GetBoolean());
        var committed = await WriteCountsAsync(host.Fixture);

        // Even a replay of a committed request must reauthorize before disclosing the receipt.
        foreach (var grant in new[] { All, Permissions.Superadmin })
        {
            host.Revoked.Add(permission);
            await DeniedAsync(grant);
            host.Revoked.Clear();
            using var replay = await host.SubmitAsync(operation, input, grant);
            Assert.Empty(GraphQlErrors(replay));
            var replayed = replay.RootElement.GetProperty("data").GetProperty(operation).GetProperty("examSessionReceipt");
            Assert.True(replayed.GetProperty("replayed").GetBoolean());
            Assert.Equal(receipt.GetProperty("sessionId").GetString(), replayed.GetProperty("sessionId").GetString());
        }
        Assert.Equal(committed, await WriteCountsAsync(host.Fixture));
    }

    private static async Task<object> CommandInputAsync(ExamSessionMutationHost host, string operation)
    {
        if (operation == "createExamSession")
            return ExamSessionMutationHost.CreateInput();

        // Seed via the actual mutation so a retry uses the same protected match and key ring.
        host.FailInvitation = operation == "retryExamSessionEntries" ? 1 : 0;
        using var result = await host.SubmitAsync("createExamSession", ExamSessionMutationHost.CreateInput(), All);
        host.FailInvitation = 0;
        Assert.Empty(GraphQlErrors(result));
        var receipt = result.RootElement.GetProperty("data").GetProperty("createExamSession").GetProperty("examSessionReceipt");
        var sessionId = receipt.GetProperty("sessionId").GetString();
        var requestId = Guid.NewGuid();
        if (operation == "addExamSessionEntries")
            return new { sessionId, requestId, expectedVersion = 1L, rows = new[] { ExamSessionMutationHost.Row() } };

        var participant = ExamSessionFixture.Participant;
        var row = new
        {
            entryId = receipt.GetProperty("rows")[0].GetProperty("entryId").GetString(),
            expectedVersion = 1L,
            firstName = participant.FirstName,
            lastName = participant.LastName,
            email = participant.Email
        };
        return new { sessionId, requestId, rows = new[] { row } };
    }

    private static async Task<(int Sessions, int Entries, int Receipts, int Attempts, int Jobs, int Events)> WriteCountsAsync(
        ExamSessionFixture fixture)
    {
        await using var context = fixture.CreateDbContext();
        return (await context.ExamSessions.CountAsync(Cancellation), await context.ExamSessionEntries.CountAsync(Cancellation),
            await context.ExamSessionSubmissions.CountAsync(Cancellation), await context.RefTests.CountAsync(Cancellation),
            await context.Jobs.CountAsync(Cancellation), await context.AuditEvents.CountAsync(Cancellation));
    }

    [Fact]
    public async Task Creation_marker_is_checked_after_access_and_only_for_an_uncommitted_request()
    {
        await using var host = await ExamSessionMutationHost.StartAsync();
        var input = JsonSerializer.SerializeToNode(ExamSessionMutationHost.CreateInput())!.AsObject();
        input["expectedCreationMarker"] = "stale-review";
        const string operation = "createExamSession";
        using var denied = await host.SubmitAsync(operation, input, Create);
        AssertDenied(denied, operation);
        using var stale = await host.SubmitAsync(operation, input, Create, CreateExamSession);
        Assert.Contains(GraphQlErrors(stale), error =>
            error.GetProperty("extensions").GetProperty("code").GetString() == "CREATION_DEFAULTS_STALE");
        await host.Fixture.AssertEmptyAsync();

        input.Remove("expectedCreationMarker");
        using var accepted = await host.SubmitAsync(operation, input, Create, CreateExamSession);
        Assert.Empty(GraphQlErrors(accepted));
        var writes = await WriteCountsAsync(host.Fixture);
        input["expectedCreationMarker"] = "stale-review";
        using var replay = await host.SubmitAsync(operation, input, Create, CreateExamSession);
        Assert.Empty(GraphQlErrors(replay));
        Assert.True(replay.RootElement.GetProperty("data").GetProperty(operation)
            .GetProperty("examSessionReceipt").GetProperty("replayed").GetBoolean());
        Assert.Equal(writes, await WriteCountsAsync(host.Fixture));
    }

    [Fact]
    public async Task Revoked_approval_cannot_turn_a_session_submission_into_an_invitation()
    {
        await using var host = await ExamSessionMutationHost.StartAsync();
        host.Revoked.Add(Approve);
        using var response = await host.SubmitAsync("createExamSession", ExamSessionMutationHost.CreateInput(),
            CreateExamSession, Create, Approve);
        Assert.Empty(GraphQlErrors(response));
        await using var context = host.Fixture.CreateDbContext();
        Assert.Equal(RefTestStatus.PendingApproval, (await context.RefTests.SingleAsync(Cancellation)).Status);
        Assert.Equal(JobType.ApprovalNotificationEmail, (await context.Jobs.SingleAsync(Cancellation)).JobType);
    }

    [Fact]
    public async Task Session_commands_bind_only_reviewed_inputs_and_return_only_nonidentifying_receipts()
    {
        await using var provider = BuildApiSchemaProvider();
        var schema = (await provider.GetRequiredService<IRequestExecutorProvider>()
            .GetExecutorAsync(cancellationToken: Cancellation)).Schema;
        var create = schema.Types.GetType<InputObjectType>("CreateExamSessionInput");
        var add = schema.Types.GetType<InputObjectType>("AddExamSessionEntriesInput");
        var retry = schema.Types.GetType<InputObjectType>("RetryExamSessionEntriesInput");
        Assert.Equal(["expectedCreationMarker", "expectedPublicationDefaults", "expectedScoringDefaults", "groupRoster", "maxTimeInMinutes", "name",
            "numberOfQuestions", "publicationOverride", "requestId", "rows", "schedule", "scheduledAt",
            "scoringOverride", "selection", "sendAutomatedInvitations", "sendAutomatedResults", "specificQuestionNumbers", "title"],
            create.Fields.Select(f => f.Name).Order(StringComparer.Ordinal));
        var standalone = schema.Types.GetType<InputObjectType>("CreateRefTestsInput");
        Assert.Equal(["expectedCreationMarker", "expectedPublicationDefaults", "expectedScoringDefaults", "groupRoster",
            "maxTimeInMinutes", "numberOfQuestions", "publicationOverride", "randomQuestionsForEachUser", "schedule",
            "scheduledAt", "scoringOverride", "sendAutomatedInvitations", "sendAutomatedResults", "specificQuestionNumbers",
            "title", "users"], standalone.Fields.Select(f => f.Name).Order(StringComparer.Ordinal));
        var users = Assert.IsAssignableFrom<InputObjectType>(standalone.Fields.Single(f => f.Name == "users").Type.NamedType());
        Assert.Equal(["email", "firstName", "lastName"], users.Fields.Select(f => f.Name).Order(StringComparer.Ordinal));
        var roster = schema.Types.GetType<InputObjectType>("GroupRosterInput");
        Assert.Equal(["bindings", "resolutions"], roster.Fields.Select(f => f.Name).Order(StringComparer.Ordinal));
        var binding = Assert.IsAssignableFrom<InputObjectType>(roster.Fields.Single(f => f.Name == "bindings").Type.NamedType());
        Assert.Equal(["expectedMemberVersion", "expectedVersion", "groupId", "inputIndex", "memberId", "rowKey"],
            binding.Fields.Select(f => f.Name).Order(StringComparer.Ordinal));
        var resolution = Assert.IsAssignableFrom<InputObjectType>(roster.Fields.Single(f => f.Name == "resolutions").Type.NamedType());
        Assert.Equal(["code", "rows"], resolution.Fields.Select(f => f.Name).Order(StringComparer.Ordinal));
        var reviewed = Assert.IsAssignableFrom<InputObjectType>(resolution.Fields.Single(f => f.Name == "rows").Type.NamedType());
        Assert.Equal(["email", "firstName", "inputIndex", "lastName", "rowKey"],
            reviewed.Fields.Select(f => f.Name).Order(StringComparer.Ordinal));
        foreach (var creation in new[] { create, standalone })
        {
            Assert.Same(roster, creation.Fields.Single(f => f.Name == "groupRoster").Type);
            var expected = Assert.IsAssignableFrom<InputObjectType>(creation.Fields
                .Single(f => f.Name == "expectedScoringDefaults").Type.NamedType());
            var custom = Assert.IsAssignableFrom<InputObjectType>(creation.Fields
                .Single(f => f.Name == "scoringOverride").Type.NamedType());
            Assert.Equal(["correct", "inCorrect", "negativeScore", "notAnswered", "passingPercentage", "penalizeGuessingStrategy"],
                expected.Fields.Select(f => f.Name).Order(StringComparer.Ordinal));
            Assert.Equal(["inCorrect", "negativeScore", "notAnswered", "passingPercentage", "penalizeGuessingStrategy"],
                custom.Fields.Select(f => f.Name).Order(StringComparer.Ordinal));

            var publicationDefaults = Assert.IsAssignableFrom<InputObjectType>(creation.Fields
                .Single(f => f.Name == "expectedPublicationDefaults").Type.NamedType());
            var publicationOverride = Assert.IsAssignableFrom<InputObjectType>(creation.Fields
                .Single(f => f.Name == "publicationOverride").Type.NamedType());
            Assert.Equal(["review", "revision", "score"],
                publicationDefaults.Fields.Select(f => f.Name).Order(StringComparer.Ordinal));
            Assert.Equal(["review", "score"],
                publicationOverride.Fields.Select(f => f.Name).Order(StringComparer.Ordinal));
        }
        var schedule = Assert.IsAssignableFrom<InputObjectType>(create.Fields.Single(f => f.Name == "schedule").Type.NamedType());
        Assert.Equal(["invitationAt", "mode", "opensAt", "startBefore", "timeZoneId", "validity"],
            schedule.Fields.Select(f => f.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["expectedVersion", "requestId", "rows", "sessionId"],
            add.Fields.Select(f => f.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["requestId", "rows", "sessionId"], retry.Fields.Select(f => f.Name).Order(StringComparer.Ordinal));
        foreach (var input in new[] { create, add, retry })
        {
            var rows = Assert.IsAssignableFrom<InputObjectType>(input.Fields.Single(f => f.Name == "rows").Type.NamedType());
            string[] expected = input == retry
                ? ["email", "entryId", "expectedVersion", "firstName", "lastName"]
                : ["email", "firstName", "lastName", "rowKey"];
            Assert.Equal(expected, rows.Fields.Select(f => f.Name).Order(StringComparer.Ordinal));
        }
        string[] OutputFields(string name) =>
            [.. schema.Types.GetType<ObjectType>(name).Fields.Where(f => !f.IsIntrospectionField)
                .Select(f => f.Name).Order(StringComparer.Ordinal)];
        Assert.Equal(["accepted", "failed", "replayed", "rows", "sessionId", "version"], OutputFields("ExamSessionReceipt"));
        Assert.Equal(["entryId", "failure", "rowKey"], OutputFields("ExamSessionRowReceipt"));
        Assert.Equal(["errorMessage", "inputIndex", "user"], OutputFields("CreateRefTestsError"));
        Assert.Equal(["token"], schema.Types.GetType<InputObjectType>("CreateRefTestSessionInput").Fields.Select(f => f.Name));
        Assert.Equal(["sessionToken"], OutputFields("ParticipantSessionDto"));
        Assert.Equal(["acknowledgeOnly", "expectedAttemptId", "noticeLanguage", "noticeOfferRevision",
                "noticeRevision", "noticeVersion", "token"],
            schema.Types.GetType<InputObjectType>("AcceptPrivacyNoticeInput").Fields
                .Select(f => f.Name).Order(StringComparer.Ordinal));
        Assert.Equal(["noticeReceiptId", "token"], schema.Types.GetType<InputObjectType>("StartRefTestInput").Fields
            .Select(f => f.Name).Order(StringComparer.Ordinal));
    }

    [Fact]
    public async Task Unknown_privilege_and_attempt_inputs_are_rejected_before_creation()
    {
        await using var host = await ExamSessionMutationHost.StartAsync();
        host.Client.DefaultRequestHeaders.Add("X-Permissions", All);
        const string query = """
            mutation($input: CreateExamSessionInput!) {
              createExamSession(input: $input) { examSessionReceipt { accepted } }
            }
            """;
        foreach (var field in new[] { "requiresApproval", "creatorName", "refTestId", "scorePublishedAtUtc", "reviewPublishedAtUtc" })
        {
            var input = JsonSerializer.SerializeToNode(ExamSessionMutationHost.CreateInput())!.AsObject();
            if (field == "refTestId")
                input["rows"]![0]![field] = Guid.NewGuid();
            else
                input[field] = field == "requiresApproval" ? false : "forged";
            using var response = await host.Client.PostAsJsonAsync("/graphql", new { query, variables = new { input } }, Cancellation);
            Assert.True(response.StatusCode is HttpStatusCode.OK or HttpStatusCode.BadRequest);
            using var result = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(Cancellation),
                cancellationToken: Cancellation);
            Assert.NotEmpty(GraphQlErrors(result));
            Assert.False(result.RootElement.TryGetProperty("data", out var data) && data.ValueKind != JsonValueKind.Null);
        }
        await host.Fixture.AssertEmptyAsync();
    }

    private static void AssertDenied(JsonDocument result, string alias)
    {
        Assert.Contains(GraphQlErrors(result), error =>
            error.GetProperty("extensions").GetProperty("code").GetString() is "AUTH_NOT_AUTHORIZED" or "AUTH_NOT_AUTHENTICATED"
            && error.GetProperty("path").EnumerateArray().Any(part =>
                part.ValueKind == JsonValueKind.String && part.GetString() == alias));
    }

    private static async Task<Guid> SeedAsync(SqliteTestDatabase database, bool completed = true)
    {
        await using var context = database.CreateContext();
        var now = DateTime.UtcNow;
        var title = RefTestTitle.Create("Title");
        var session = ExamSession.Create(Guid.NewGuid(), "Sitting", title.Id,
            new ExamSessionSettings(1, 20, ExamQuestionSelection.Fixed, ["1"], ["q"], false, false, null,
                scoringPolicy: new ScoringPolicy(new(70, 1, -1, 0, false, false), ScoringOrigin.Upgrade, now, 1)), now);
        context.RefTestTitles.Add(title);
        context.ExamSessions.Add(session);
        var entries = new List<ExamSessionEntry>();
        for (var i = 1; i <= (completed ? 5 : 1); i++)
        {
            var entry = session.AddEntry(session.CreationRequestId, Guid.NewGuid(), i, now);
            var attempt = CreateAttempt(title.Id);
            entry.LinkAttempt(attempt, now);
            if (completed)
            {
                attempt.AcceptPrivacyNotice("v1", now);
                attempt.Start("v1", now);
                attempt.Complete(1, 1, 1, 73.5, [], [], [], now: now.AddMinutes(1));
            }
            entries.Add(entry);
            context.RefTests.Add(attempt);
        }
        context.ExamSessionEntries.AddRange(entries);
        context.ExamSessionSubmissions.Add(session.ConfirmSubmission(
            session.CreationRequestId, ExamSessionOperation.Create, entries, now));
        if (completed)
            session.LockRoster(now);
        else
            context.RefTests.Add(CreateAttempt(title.Id));
        await context.SaveChangesAsync(Cancellation);
        return session.Id;
    }

    /// <summary>Track only command counts and selected column names, never parameters or raw statements.</summary>
    private sealed class QueryProbe : DbCommandInterceptor
    {
        public int Commands { get; private set; }
        public bool ReadScores { get; private set; }

        public void Reset()
        {
            Commands = 0;
            ReadScores = false;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(
            DbCommand command, CommandEventData eventData, InterceptionResult<DbDataReader> result,
            CancellationToken cancellationToken = default)
        {
            Commands++;
            ReadScores |= command.CommandText.Contains(".\"Percentage\"", StringComparison.Ordinal) ||
                          command.CommandText.Contains(".\"ScoringPolicy\"", StringComparison.Ordinal) ||
                          command.CommandText.Contains(".\"Passed\"", StringComparison.Ordinal) ||
                          command.CommandText.Contains(".\"CompletionId\"", StringComparison.Ordinal) ||
                          command.CommandText.Contains(".\"QuestionScore\"", StringComparison.Ordinal) ||
                          command.CommandText.Contains(".\"AnswerScore\"", StringComparison.Ordinal) ||
                          command.CommandText.Contains(".\"AnswerTotal\"", StringComparison.Ordinal);
            return ValueTask.FromResult(result);
        }
    }
}
