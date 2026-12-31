using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.ExamSessions;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Queries;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionFixture;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ExamSessionQueryTests
{
    [Theory]
    [InlineData("SQLite")]
    [InlineData("SqlServer")]
    [InlineData("MySQL")]
    [InlineData("PostgreSQL")]
    public void Providers_translate_bounded_pages_and_only_aggregate_results_for_authorized_users(string provider)
    {
        using var context = new RefTestManagementContext(Options(provider));
        var id = Guid.NewGuid();
        foreach (var includeResults in new[] { false, true })
        {
            var aggregate = ExamSessionQueries.Summary(context, id, includeResults).ToQueryString();
            var page = ExamSessionQueries.Roster(context, id, includeResults).Take(21).ToQueryString();
            Assert.Contains("GROUP BY", aggregate, StringComparison.OrdinalIgnoreCase);
            Assert.Equal(includeResults, aggregate.Contains("AVG(", StringComparison.OrdinalIgnoreCase));
            Assert.Contains("ORDER BY", page, StringComparison.OrdinalIgnoreCase);
            Assert.Contains(provider == "SqlServer" ? "TOP(" : "LIMIT", page, StringComparison.OrdinalIgnoreCase);
            foreach (var column in new[] { "ScoringPolicy", "Passed", "CompletionId", "Percentage", "AnswerScore", "AnswerTotal" })
            {
                var name = provider switch
                {
                    "SqlServer" => $".[{column}]",
                    "MySQL" => $".`{column}`",
                    _ => $".\"{column}\""
                };
                Assert.Equal(includeResults, page.Contains(name, StringComparison.Ordinal));
                Assert.Equal(includeResults && column == "Percentage", aggregate.Contains(name, StringComparison.Ordinal));
            }
            foreach (var sql in new[] { aggregate, page })
            {
                Assert.DoesNotContain("ProtectedMatch", sql);
                Assert.DoesNotContain("EmailLookupKey", sql);
                Assert.DoesNotContain("Token", sql);
                Assert.DoesNotContain("QuestionIds", sql);
            }
        }
    }

    [Fact]
    public async Task Schedule_defaults_are_distinct_from_overrides_and_delivery_totals_cover_the_entire_sitting()
    {
        using var fixture = new ExamSessionFixture { Now = new DateTimeOffset(2031, 2, 1, 8, 0, 0, TimeSpan.Zero) };
        var created = await fixture.Handler().HandleAsync(Create(103), Cancellation);
        var opening = fixture.Now.UtcDateTime;
        var later = new RefTestSchedule(InvitationMode.AtOpening, opening.AddDays(1), opening.AddDays(1),
            opening.AddDays(2), "Europe/Brussels");
        await using (var context = fixture.CreateDbContext())
        {
            var attempts = await context.RefTests.ToDictionaryAsync(t => t.ExamSessionEntryId!.Value, Cancellation);
            var session = await context.ExamSessions.SingleAsync(Cancellation);
            session.LockRoster(opening);
            Start(attempts[created.Rows[1].EntryId], opening);
            var first = attempts[created.Rows[0].EntryId];
            first.ReplaceSchedule(later);
            first.SendInvitation(opening);
            attempts[created.Rows[^1].EntryId].SendInvitation(opening);
            var excluded = attempts[created.Rows[^2].EntryId];
            excluded.SendInvitation(opening);
            excluded.Anonymize(opening);
            await context.SaveChangesAsync(Cancellation);
        }

        await using var app = await StartApiTestServerAsync(fixture);
        using var client = app.GetTestClient();
        var data = await QueryAsync(client, $$"""
            { examSession(id: "{{created.SessionId}}") {
                version canReschedule
                settings { schedule { opensAtUtc startBeforeUtc validitySeconds } }
                roster(first: 2) {
                  nodes { isScheduleOverride invitationSent schedule { invitationAtUtc timeZoneId startBeforeUtc } }
                  summary { deliveredCount }
                }
            } }
            """);
        var sessionView = data.GetProperty("examSession");
        Assert.False(sessionView.GetProperty("canReschedule").GetBoolean());
        var defaults = sessionView.GetProperty("settings").GetProperty("schedule");
        Assert.Equal(opening, defaults.GetProperty("opensAtUtc").GetDateTime());
        Assert.Equal(opening.AddDays(7), defaults.GetProperty("startBeforeUtc").GetDateTime());
        Assert.Equal(604800, defaults.GetProperty("validitySeconds").GetInt64());
        var page = sessionView.GetProperty("roster");
        Assert.Equal(2, page.GetProperty("summary").GetProperty("deliveredCount").GetInt32());
        var nodes = page.GetProperty("nodes");
        Assert.True(nodes[0].GetProperty("isScheduleOverride").GetBoolean());
        Assert.True(nodes[0].GetProperty("invitationSent").GetBoolean());
        var schedule = nodes[0].GetProperty("schedule");
        Assert.Equal("Europe/Brussels", schedule.GetProperty("timeZoneId").GetString());
        Assert.Equal(later.OpensAtUtc, schedule.GetProperty("invitationAtUtc").GetDateTime());
        Assert.Equal(later.StartBeforeUtc, schedule.GetProperty("startBeforeUtc").GetDateTime());
        Assert.False(nodes[1].GetProperty("isScheduleOverride").GetBoolean());
        Assert.False(nodes[1].GetProperty("invitationSent").GetBoolean());
    }

    [Fact]
    public async Task All_pages_reconcile_123_confirmed_entries_and_refresh_after_a_retry()
    {
        using var fixture = new ExamSessionFixture { RequiresApproval = true };
        var first = await fixture.Handler().HandleAsync(Create(8), Cancellation);
        fixture.RequiresApproval = false;
        fixture.Now = fixture.Now.AddMinutes(1);
        var added = await fixture.Handler().HandleAsync(new AddExamSessionEntriesCommand(
            first.SessionId, Guid.NewGuid(), first.CommittedVersion, Create(113).Rows), Cancellation);
        fixture.RequiresApproval = true;
        fixture.FailApproval = true;
        fixture.Now = fixture.Now.AddMinutes(1);
        var failed = await fixture.Handler().HandleAsync(new AddExamSessionEntriesCommand(
            first.SessionId, Guid.NewGuid(), added.CommittedVersion, Create(2).Rows), Cancellation);
        Assert.Equal(0, failed.Accepted);
        fixture.FailApproval = false;
        await PrepareOutcomesAsync(fixture, first, added);

        var order = first.Rows.Concat(added.Rows).Concat(failed.Rows).Select(row => row.EntryId).ToArray();
        await using var app = await StartApiTestServerAsync(fixture);
        using var client = app.GetTestClient();
        await CheckPagesAsync(client, first.SessionId, order, 20, retried: false);
        await CheckPagesAsync(client, first.SessionId, order, 100, retried: false);
        var provider = Environment.GetEnvironmentVariable("RTM895_TEST_PROVIDER");
        if (provider is "SqlServer" or "MySQL" or "PostgreSQL")
            await VerifyDisposableProviderAsync(fixture, provider, first.SessionId, order);

        var retry = await fixture.Handler().HandleAsync(Retry(failed, 0), Cancellation);
        Assert.Equal(1, retry.Accepted);
        await CheckPagesAsync(client, first.SessionId, order, 20, retried: true);
        await CheckPagesAsync(client, first.SessionId, order, 100, retried: true);
    }

    // The default checks need no database servers. During an explicit provider rehearsal,
    // run the same GraphQL cursors and aggregates on an isolated copy of the synthetic data.
    private static async Task VerifyDisposableProviderAsync(
        ExamSessionFixture fixture, string provider, Guid sessionId, Guid[] order)
    {
        if (!ushort.TryParse(Environment.GetEnvironmentVariable("RTM895_TEST_PORT"), out var port) || port == 0)
            throw new InvalidOperationException("An isolated loopback port is required.");
        var password = Environment.GetEnvironmentVariable("RTM895_TEST_PASSWORD");
        if (string.IsNullOrEmpty(password) || !password.All(char.IsAsciiLetterOrDigit))
            throw new InvalidOperationException("A temporary alphanumeric test password is required.");

        var database = $"rtm895_{Guid.NewGuid():N}";
        var connection = provider switch
        {
            "SqlServer" => $"Server=127.0.0.1,{port};Database={database};User Id=sa;Password={password};TrustServerCertificate=True",
            "PostgreSQL" => $"Host=127.0.0.1;Port={port};Database={database};Username=postgres;Password={password}",
            "MySQL" => $"Server=127.0.0.1;Port={port};Database={database};User=root;Password={password}",
            _ => throw new ArgumentOutOfRangeException(nameof(provider))
        };
        var factory = new ProviderFactory(Options(provider, connection));
        await using var target = factory.CreateDbContext();
        await target.Database.EnsureCreatedAsync(Cancellation);
        await using var source = fixture.CreateDbContext();
        target.AddRange(await source.RefTestTitles.ToListAsync(Cancellation));
        target.AddRange(await source.ExamSessions.ToListAsync(Cancellation));
        target.AddRange(await source.ExamSessionSubmissions.ToListAsync(Cancellation));
        target.AddRange(await source.ExamSessionEntries.ToListAsync(Cancellation));
        target.AddRange(await source.RefTests.ToListAsync(Cancellation));
        // SQLite materializes UTC instants without their DateTime kind. EF's CurrentValue
        // setter compares ticks only and ignores a kind-only change, so set the CLR value.
        foreach (var property in target.ChangeTracker.Entries().SelectMany(e => e.Properties))
            if (property.CurrentValue is DateTime value)
                property.Metadata.PropertyInfo!.SetValue(property.EntityEntry.Entity,
                    DateTime.SpecifyKind(value, DateTimeKind.Utc));
        await target.SaveChangesAsync(Cancellation);
        await using var app = await StartApiTestServerAsync(factory);
        using var client = app.GetTestClient();
        await CheckPagesAsync(client, sessionId, order, 20, retried: false);
        await CheckPagesAsync(client, sessionId, order, 100, retried: false);
    }

    private static DbContextOptions<RefTestManagementContext> Options(string provider, string? connection = null)
    {
        var builder = new DbContextOptionsBuilder<RefTestManagementContext>();
        return provider switch
        {
            "SqlServer" => builder.UseSqlServer(connection).Options,
            "PostgreSQL" => builder.UseNpgsql(connection).Options,
            "MySQL" => builder.UseMySQL(connection ?? "Server=127.0.0.1").Options,
            "SQLite" => builder.UseSqlite("Data Source=:memory:").Options,
            _ => throw new ArgumentOutOfRangeException(nameof(provider))
        };
    }

    private sealed class ProviderFactory(DbContextOptions<RefTestManagementContext> options)
        : IDbContextFactory<RefTestManagementContext>
    {
        public RefTestManagementContext CreateDbContext() => new(options);
    }

    private static async Task PrepareOutcomesAsync(
        ExamSessionFixture fixture, ExamSessionCreationOutcome first, ExamSessionCreationOutcome added)
    {
        await using var context = fixture.CreateDbContext();
        var now = fixture.Now.UtcDateTime;
        var attempts = await context.RefTests.ToDictionaryAsync(t => t.ExamSessionEntryId!.Value, Cancellation);
        foreach (var row in first.Rows.Skip(5))
            attempts[row.EntryId].Reject("Fixture");
        var session = await context.ExamSessions.SingleAsync(Cancellation);
        session.LockRoster(now);
        var batch = added.Rows.Select(row => attempts[row.EntryId]).ToArray();

        // Leave ten pending and twelve in progress. Complete 86 plus one later withdrawn.
        foreach (var test in batch[10..109])
            Start(test, now);
        var completed = batch[22..109];
        for (var index = 0; index < completed.Length; index++)
        {
            var score = index == 0 ? 0 : 2;
            completed[index].Complete(score, score, 2, score * 50, [], [], [], now: now);
        }
        // The historical zero belongs in the average, the two missing grades do not.
        // None of the three can be assigned a retrospective verdict.
        foreach (var test in new[] { completed[0], completed[84], completed[85] })
        {
            context.Entry(test).Property(t => t.ScoringPolicy).CurrentValue = null;
            context.Entry(test).Property(t => t.Passed).CurrentValue = null;
            context.Entry(test).Property(t => t.CompletionId).CurrentValue = null;
        }
        foreach (var test in completed[84..86])
            context.Entry(test).Property(t => t.Percentage).CurrentValue = null;
        var withdrawn = completed[^1];
        withdrawn.Anonymize(now);
        var entry = await context.ExamSessionEntries.SingleAsync(e => e.Id == withdrawn.ExamSessionEntryId, Cancellation);
        entry.Exclude(ExamEntryDisposition.Withdrawn, now);
        foreach (var test in batch[109..])
            test.Expire(now);
        await context.SaveChangesAsync(Cancellation);
    }

    private static async Task CheckPagesAsync(
        HttpClient client, Guid sessionId, Guid[] order, int size, bool retried)
    {
        var offset = 0;
        string? after = null;
        do
        {
            var args = after == null && size == 20
                ? ""
                : $"(first: {size}, after: {JsonSerializer.Serialize(after)})";
            var page = await ReadRosterAsync(client, sessionId, args);
            var nodes = page.GetProperty("nodes").EnumerateArray().ToArray();
            Assert.Equal(123, page.GetProperty("totalCount").GetInt32());
            Assert.Equal(order.Skip(offset).Take(size), nodes.Select(Id));
            Assert.Equal(Math.Min(size, 123 - offset), nodes.Length);
            var summary = page.GetProperty("summary");
            Assert.Equal(123, summary.GetProperty("confirmedCount").GetInt32());
            Assert.Equal(123, summary.GetProperty("rosterCount").GetInt32());
            Assert.Equal(retried ? 6 : 5, summary.GetProperty("pendingApproval").GetInt32());
            Assert.Equal(3, summary.GetProperty("rejected").GetInt32());
            Assert.Equal(10, summary.GetProperty("pending").GetInt32());
            Assert.Equal(12, summary.GetProperty("inProgress").GetInt32());
            Assert.Equal(86, summary.GetProperty("completed").GetInt32());
            Assert.Equal(4, summary.GetProperty("expired").GetInt32());
            Assert.Equal(retried ? 1 : 2, summary.GetProperty("uncreatedCount").GetInt32());
            Assert.Equal(1, summary.GetProperty("excludedCount").GetInt32());
            Assert.Equal(1, summary.GetProperty("withdrawnCount").GetInt32());
            Assert.Equal(84, summary.GetProperty("gradedCount").GetInt32());
            Assert.Equal(8300d / 84, summary.GetProperty("meanPercentage").GetDouble(), 9);
            foreach (var excluded in nodes.Where(node => node.GetProperty("excluded").GetBoolean()))
                AssertExcluded(excluded);
            foreach (var node in nodes.Where(node => node.GetProperty("status").GetString() == "COMPLETED"))
            {
                var score = node.GetProperty("percentage");
                var expected = score.ValueKind == JsonValueKind.Null ? "UNGRADED"
                    : score.GetDouble() == 0 ? "POLICY_UNKNOWN" : "PASSED";
                Assert.Equal(expected, node.GetProperty("scoringOutcome").GetString());
                if (expected == "PASSED")
                    Assert.Equal(80, node.GetProperty("passingPercentage").GetInt32());
                else
                    Assert.Equal(JsonValueKind.Null, node.GetProperty("passingPercentage").ValueKind);
            }

            var info = page.GetProperty("pageInfo");
            var edges = page.GetProperty("edges").EnumerateArray().ToArray();
            Assert.Equal(nodes.Select(Id), edges.Select(edge => Id(edge.GetProperty("node"))));
            Assert.Equal(info.GetProperty("startCursor").GetString(), edges[0].GetProperty("cursor").GetString());
            Assert.Equal(info.GetProperty("endCursor").GetString(), edges[^1].GetProperty("cursor").GetString());
            if (offset == size)
            {
                var before = info.GetProperty("startCursor").GetString();
                var previous = await ReadRosterAsync(client, sessionId,
                    $"(last: {size}, before: {JsonSerializer.Serialize(before)})");
                Assert.Equal(order.Take(size), previous.GetProperty("nodes").EnumerateArray().Select(Id));
            }
            offset += nodes.Length;
            Assert.Equal(offset < order.Length, info.GetProperty("hasNextPage").GetBoolean());
            after = info.GetProperty("endCursor").GetString();
            Assert.False(string.IsNullOrEmpty(after));
        } while (offset < order.Length);
    }

    [Fact]
    public async Task Same_title_sessions_isolate_zero_results_exclusions_and_removed_rows()
    {
        using var fixture = new ExamSessionFixture();
        var first = await fixture.Handler().HandleAsync(Create(1), Cancellation);
        var second = await fixture.Handler().HandleAsync(Create(3), Cancellation);
        await using (var context = fixture.CreateDbContext())
        {
            Assert.Single(await context.RefTestTitles.ToListAsync(Cancellation));
            var now = fixture.Now.UtcDateTime;
            var tests = await context.RefTests.ToDictionaryAsync(t => t.ExamSessionEntryId!.Value, Cancellation);
            var entries = await context.ExamSessionEntries.ToDictionaryAsync(e => e.Id, Cancellation);
            foreach (var session in await context.ExamSessions.ToListAsync(Cancellation))
                session.LockRoster(now);
            var zero = tests[first.Rows[0].EntryId];
            Start(zero, now);
            zero.Complete(0, 0, 2, 0, [], [], [], now: now);

            var entry = entries[second.Rows[0].EntryId];
            var erased = tests[entry.Id];
            Start(erased, now);
            erased.Complete(2, 2, 2, 100, [], [], [], now: now);
            erased.Anonymize(now);
            entry.Exclude(ExamEntryDisposition.Anonymized, now);
            var removed = entries[second.Rows[1].EntryId];
            removed.Exclude(ExamEntryDisposition.Removed, now);
            context.RefTests.Remove(tests[removed.Id]);
            await context.SaveChangesAsync(Cancellation);
        }

        await using var app = await StartApiTestServerAsync(fixture);
        using var client = app.GetTestClient();
        var scored = await ReadRosterAsync(client, first.SessionId);
        Assert.Equal(1, scored.GetProperty("summary").GetProperty("gradedCount").GetInt32());
        Assert.Equal(0d, scored.GetProperty("summary").GetProperty("meanPercentage").GetDouble());
        var row = Assert.Single(scored.GetProperty("nodes").EnumerateArray());
        Assert.Equal(first.Rows[0].EntryId, Id(row));
        Assert.Equal(0d, row.GetProperty("percentage").GetDouble());
        Assert.Equal("FAILED", row.GetProperty("scoringOutcome").GetString());
        Assert.Equal(80, row.GetProperty("passingPercentage").GetInt32());
        Assert.NotNull(row.GetProperty("refTestId").GetString());

        var unscored = await ReadRosterAsync(client, second.SessionId);
        var summary = unscored.GetProperty("summary");
        Assert.Equal(3, summary.GetProperty("confirmedCount").GetInt32());
        Assert.Equal(2, summary.GetProperty("rosterCount").GetInt32());
        Assert.Equal(1, summary.GetProperty("removedCount").GetInt32());
        Assert.Equal(1, summary.GetProperty("pending").GetInt32());
        Assert.Equal(1, summary.GetProperty("anonymizedCount").GetInt32());
        Assert.Equal(0, summary.GetProperty("withdrawnCount").GetInt32());
        Assert.Equal(0, summary.GetProperty("completed").GetInt32());
        Assert.Equal(0, summary.GetProperty("gradedCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, summary.GetProperty("meanPercentage").ValueKind);
        var nodes = unscored.GetProperty("nodes").EnumerateArray().ToArray();
        Assert.Equal(new[] { second.Rows[0].EntryId, second.Rows[2].EntryId }, nodes.Select(Id));
        AssertExcluded(nodes[0]);
        Assert.Equal("UNGRADED", nodes[1].GetProperty("scoringOutcome").GetString());
        Assert.Equal(JsonValueKind.Null, nodes[1].GetProperty("passingPercentage").ValueKind);
    }

    [Fact]
    public async Task PaginatedStaffSelectionCannotBypassAReviewPauseThroughAliases()
    {
        await using var host = await ExamSessionMutationHost.StartAsync();
        await host.Fixture.Handler().HandleAsync(Create(1), Cancellation);
        await using (var context = host.Fixture.CreateDbContext())
        {
            var now = host.Fixture.Now.UtcDateTime;
            (await context.ExamSessions.SingleAsync(Cancellation)).LockRoster(now);
            var test = await context.RefTests.SingleAsync(Cancellation);
            Start(test, now);
            test.Complete(1, 1, 2, 50, ["a1"], ["q2"], ["a2"], now: now);
            await context.SaveChangesAsync(Cancellation);
        }

        const string query = """
            { refTests(first: 1) { nodes { answerScore chosen: selectedAnswerIds wrongQuestionIds wrongAnswerIds } } }
            """;
        foreach (var enabled in new[] { false, true })
        {
            host.Values = host.Values with
            {
                Features = host.Values.Features.With(SettingId.FeatureStaffQuestionReview, enabled)
            };
            var data = await QueryAsync(host.Client, query);
            var row = Assert.Single(data.GetProperty("refTests").GetProperty("nodes").EnumerateArray());
            Assert.Equal(1, row.GetProperty("answerScore").GetInt32());
            foreach (var field in new[] { "chosen", "wrongQuestionIds", "wrongAnswerIds" })
                Assert.Equal(enabled ? 1 : 0, row.GetProperty(field).GetArrayLength());
        }
    }

    [Fact]
    public async Task QuestionReviewRedactsSessionSelectionsAndRestoresWithoutLosingRosterAccess()
    {
        await using var host = await ExamSessionMutationHost.StartAsync();
        var created = await host.Fixture.Handler().HandleAsync(Create(1, ExamQuestionSelection.Fixed), Cancellation);
        var query = $$"""
            { examSession(id: "{{created.SessionId}}") {
                settings { numberOfQuestions fixed: specificQuestionNumbers shared: sharedQuestionIds }
                roster(first: 1) { totalCount }
            } }
            """;
        foreach (var enabled in new[] { true, false, true })
        {
            host.Values = host.Values with
            {
                Features = host.Values.Features.With(SettingId.FeatureStaffQuestionReview, enabled)
            };
            var data = await QueryAsync(host.Client, query);
            var session = data.GetProperty("examSession");
            Assert.Equal(1, session.GetProperty("roster").GetProperty("totalCount").GetInt32());
            var settings = session.GetProperty("settings");
            Assert.Equal(2, settings.GetProperty("numberOfQuestions").GetInt32());
            foreach (var field in new[] { "fixed", "shared" })
            {
                if (enabled)
                    Assert.Equal(2, settings.GetProperty(field).GetArrayLength());
                else
                    Assert.Equal(JsonValueKind.Null, settings.GetProperty(field).ValueKind);
            }
        }
    }

    [Fact]
    public async Task Directory_pages_tied_sessions_in_stable_order_and_an_empty_session_has_no_mean()
    {
        using var database = SqliteTestDatabase.Create();
        var title = RefTestTitle.Create("Shared");
        var settings = new ExamSessionSettings(1, 25, ExamQuestionSelection.SharedRandom, [], ["q"], false, true, null);
        var now = DateTime.UtcNow;
        var sessions = Enumerable.Range(0, 22).Select(i =>
            ExamSession.Create(Guid.NewGuid(), "Sitting", title.Id, settings, i == 0 ? now.AddDays(1) : now)).ToArray();
        await using (var context = database.CreateContext())
        {
            context.RefTestTitles.Add(title);
            context.ExamSessions.AddRange(sessions);
            await context.SaveChangesAsync(Cancellation);
        }

        await using var app = await StartApiTestServerAsync(database);
        using var client = app.GetTestClient();
        var first = await QueryAsync(client, "{ examSessions { totalCount nodes { id } pageInfo { endCursor hasNextPage } } }");
        var directory = first.GetProperty("examSessions");
        Assert.Equal(22, directory.GetProperty("totalCount").GetInt32());
        Assert.Equal(20, directory.GetProperty("nodes").GetArrayLength());
        var info = directory.GetProperty("pageInfo");
        Assert.True(info.GetProperty("hasNextPage").GetBoolean());
        var next = await QueryAsync(client, $$"""
            { examSessions(first: 20, after: {{info.GetProperty("endCursor").GetRawText()}}) {
                nodes { id } pageInfo { hasNextPage }
            } }
            """);
        var last = next.GetProperty("examSessions");
        Assert.False(last.GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
        Assert.Equal(sessions.OrderByDescending(s => s.CreatedAtUtc).ThenBy(s => s.Id).Select(s => s.Id),
            directory.GetProperty("nodes").EnumerateArray().Concat(last.GetProperty("nodes").EnumerateArray()).Select(Id));

        var empty = await ReadRosterAsync(client, sessions[0].Id);
        Assert.Empty(empty.GetProperty("nodes").EnumerateArray());
        Assert.Equal(0, empty.GetProperty("summary").GetProperty("rosterCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, empty.GetProperty("summary").GetProperty("meanPercentage").ValueKind);
        var missing = await QueryAsync(client, $$"""{ examSession(id: "{{Guid.NewGuid()}}") { id } }""");
        Assert.Equal(JsonValueKind.Null, missing.GetProperty("examSession").ValueKind);
    }

    [Fact]
    public async Task Directory_and_roster_reject_out_of_range_page_sizes()
    {
        using var fixture = new ExamSessionFixture();
        var created = await fixture.Handler().HandleAsync(Create(1), Cancellation);
        await using var app = await StartApiTestServerAsync(fixture);
        using var client = app.GetTestClient();
        client.DefaultRequestHeaders.Accept.ParseAdd("application/json");
        foreach (var size in new[] { -1, 101 })
        {
            using var sessions = await ExecuteGraphQlAsync(client,
                $$"""{ examSessions(first: {{size}}) { totalCount } }""", Cancellation, "ref-tests:*");
            Assert.NotEmpty(GraphQlErrors(sessions));
            using var roster = await ExecuteGraphQlAsync(client,
                $$"""{ examSession(id: "{{created.SessionId}}") { roster(first: {{size}}) { totalCount } } }""",
                Cancellation, "ref-tests:*");
            Assert.NotEmpty(GraphQlErrors(roster));
        }
    }

    private static void Start(RefTest attempt, DateTime now)
    {
        attempt.AcceptPrivacyNotice("v1", now);
        attempt.Start("v1", now);
    }

    private static void AssertExcluded(JsonElement node)
    {
        Assert.True(node.GetProperty("excluded").GetBoolean());
        string[] fields = ["name", "email", "status", "refTestId", "percentage", "questionScore", "answerScore", "answerTotal",
            "schedule", "isScheduleOverride", "invitationSent", "scoringOutcome", "passingPercentage"];
        foreach (var field in fields)
            Assert.Equal(JsonValueKind.Null, node.GetProperty(field).ValueKind);
    }

    private static Guid Id(JsonElement row) => Guid.Parse(row.GetProperty("id").GetString()!);

    private static async Task<JsonElement> ReadRosterAsync(HttpClient client, Guid sessionId, string args = "")
    {
        var data = await QueryAsync(client, $$"""
            {
              examSession(id: "{{sessionId}}") {
                roster{{args}} {
                  totalCount
                  pageInfo { hasNextPage startCursor endCursor }
                  edges { cursor node { id } }
                  nodes {
                    id name email refTestId status excluded percentage questionScore answerScore answerTotal
                    schedule { mode } isScheduleOverride invitationSent scoringOutcome passingPercentage
                  }
                  summary {
                    rosterCount confirmedCount removedCount excludedCount uncreatedCount
                    pendingApproval rejected pending inProgress completed expired
                    gradedCount meanPercentage withdrawnCount anonymizedCount
                  }
                }
              }
            }
            """);
        return data.GetProperty("examSession").GetProperty("roster");
    }

    private static async Task<JsonElement> QueryAsync(HttpClient client, string query)
    {
        using var response = await ExecuteGraphQlAsync(client, query, Cancellation, "ref-tests:*");
        Assert.Empty(GraphQlErrors(response));
        return response.RootElement.GetProperty("data").Clone();
    }
}
