using System.Net;
using System.Reflection;
using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Services;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Extensions;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Handball.Belgium.RefTestManagement.Infrastructure.Queries;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionFixture;
using Grants = Handball.Belgium.RefTestManagement.Security.Permissions.RefTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>
/// Exercise the API, SQLite outbox, claim and keyed handlers together. Advance the clock and
/// pump jobs explicitly. Only test identities, IHF, event delivery and outbound HTTP are simulated.
/// </summary>
public sealed class ExamScheduleWorkflowTests : IAsyncLifetime, ILivePermissionVerifier
{
    private static readonly DateTimeOffset Opening = new(2031, 2, 11, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Cutoff = Opening.AddDays(7);
    private const string Zone = "Europe/Brussels";
    private const string ParticipantFields = """
        availability serverTimeUtc opensAtUtc startBeforeUtc startedAt maxTimeInMinutes
        scoreAvailability reviewAvailability selectedAnswerIds questionScore questions { id }
        """;
    private readonly ExamSessionFixture _clock = new() { Now = Opening.AddDays(-10) };
    private readonly CapturedMail _mail = new();
    private WebApplication _app = null!;
    private HttpClient _staff = null!;
    private HttpClient _first = null!;
    private HttpClient _second = null!;
    private string? _revoked;
    private int _starts;
    private int _questionReads;

    [Fact]
    public async Task Original_links_wait_ten_days_then_only_the_running_exam_survives_the_cutoff()
    {
        var session = await CreateAsync(Opening);
        await ProcessAsync(JobType.InvitationEmail, 2);
        var (first, second) = await LinksAsync(session);
        var early = await WelcomeAsync(_first, first);
        Assert.Equal("WAITING", early.GetProperty("availability").GetString());
        Assert.Equal("UNAVAILABLE", early.GetProperty("scoreAvailability").GetString());
        Assert.Equal("UNAVAILABLE", early.GetProperty("reviewAvailability").GetString());
        Assert.Equal(_clock.Now, early.GetProperty("serverTimeUtc").GetDateTimeOffset());
        Assert.Equal(Opening, early.GetProperty("opensAtUtc").GetDateTimeOffset());
        Assert.Equal(Cutoff, early.GetProperty("startBeforeUtc").GetDateTimeOffset());
        Assert.Empty(early.GetProperty("questions").EnumerateArray());
        Assert.Empty(early.GetProperty("selectedAnswerIds").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, early.GetProperty("questionScore").ValueKind);
        Assert.Equal(JsonValueKind.Null, early.GetProperty("startedAt").ValueKind);
        var firstReceipt = await ConsentAsync(_first, first);
        var secondReceipt = await ConsentAsync(_second, second);
        await DeniedStartAsync(_first, first, firstReceipt, "RefTestValidationError");
        await ExpectErrorAsync(_second, RosterQuery, new { id = session }, "AUTH_NOT_AUTHENTICATED");

        _clock.Now = Opening.AddSeconds(-1);
        await DeniedStartAsync(_second, second, secondReceipt, "RefTestValidationError");
        Assert.Equal(0, _starts);
        Assert.Equal(0, _questionReads);
        await using var db = _clock.CreateDbContext();
        Assert.Null((await db.ExamSessions.AsNoTracking().SingleAsync(Cancellation)).RosterLockedAtUtc);
        Assert.False(await db.RefTests.AnyAsync(t => t.StartedAt != null, Cancellation));

        _clock.Now = Opening;
        Assert.Equal("READY", (await WelcomeAsync(_first, first)).GetProperty("availability").GetString());
        Assert.Empty(await DueAsync(db));
        _clock.Now = Cutoff.AddSeconds(-1);
        Assert.Empty(await DueAsync(db));
        var credential = await ExchangeAsync(_first, first);
        var started = await ParticipantAsync(_first, "startRefTest", new { token = credential, noticeReceiptId = firstReceipt });
        Assert.Equal(2, started.GetProperty("questions").GetArrayLength());
        var start = _clock.Now;
        Assert.Equal(start, started.GetProperty("startedAt").GetDateTimeOffset());

        // The scan is deliberately late. The running participant can resume without a saved answer.
        _clock.Now = Cutoff;
        var pendingId = Assert.Single(await DueAsync(db));
        Assert.True(await db.RefTests.AnyAsync(t => t.Id == pendingId && t.Status == RefTestStatus.Pending, Cancellation));
        await DeniedStartAsync(_second, second, secondReceipt, "RefTestExpiredError");
        var resumed = await ParticipantAsync(_first, "startRefTest", new { token = first });
        Assert.Equal(start, resumed.GetProperty("startedAt").GetDateTimeOffset());
        Assert.Empty(resumed.GetProperty("selectedAnswerIds").EnumerateArray());
        Assert.Equal(1, _starts);
        Assert.Equal(start.UtcDateTime, (await db.ExamSessions.AsNoTracking().SingleAsync(Cancellation)).RosterLockedAtUtc);

        var running = await db.RefTests.AsNoTracking().SingleAsync(t => t.Status == RefTestStatus.InProgress, Cancellation);
        var page = await PageAsync(session);
        var runningId = Row(page).GetProperty("refTestId").GetString();
        // Queue work against the original deadline, then extend through the actual staff mutation.
        await using (var scope = _app.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<IJobEnqueueService>().EnqueueRefTestExpirationAsync(
                new RefTestExpirationPayload(running.Id, RefTestExpirationAction.AutoComplete),
                start.AddMinutes(31).UtcDateTime, cancellationToken: Cancellation);
        var extension = await StaffMutationAsync("extendRefTestTime", new { id = runningId, additionalMinutes = 10 },
            "refTest { maxTimeInMinutes }");
        Assert.Equal(40, extension.GetProperty("refTest").GetProperty("maxTimeInMinutes").GetInt32());
        _clock.Now = start.AddMinutes(35);
        await ProcessAsync(JobType.RefTestExpiration, 1);
        Assert.Empty(await DueAsync(db));
        var extended = await WelcomeAsync(_first, credential);
        Assert.Equal("RUNNING", extended.GetProperty("availability").GetString());
        Assert.Equal(40, extended.GetProperty("maxTimeInMinutes").GetInt32());
        var saved = await ParticipantAsync(_first, "saveRefTestProgress",
            new { token = credential, selectedAnswerIds = new[] { "a1" }, currentQuestionIndex = 1, language = "en" });
        Assert.Single(saved.GetProperty("selectedAnswerIds").EnumerateArray());
        _clock.Now = start.AddMinutes(40).AddSeconds(59);
        var reads = _questionReads;
        var completed = await ParticipantAsync(_first, "completeRefTest",
            new { token = credential, selectedAnswerIds = new[] { "a1" }, language = "en" });
        Assert.Equal("COMPLETED", completed.GetProperty("availability").GetString());
        Assert.Equal("RELEASED", completed.GetProperty("scoreAvailability").GetString());
        Assert.Equal("PENDING", completed.GetProperty("reviewAvailability").GetString());
        Assert.Equal(1, completed.GetProperty("questionScore").GetInt32());
        Assert.Empty(completed.GetProperty("questions").EnumerateArray());
        Assert.Empty(completed.GetProperty("selectedAnswerIds").EnumerateArray());
        Assert.Equal(reads, _questionReads);
        await CheckPagesAsync(session, completed: 1, expired: 1);
    }

    [Fact]
    public async Task First_start_freezes_defaults_then_only_the_waiting_sibling_gets_new_dates_on_the_delivered_link()
    {
        var session = await CreateAsync(Opening);
        await ProcessAsync(JobType.InvitationEmail, 2);
        var (first, second) = await LinksAsync(session);
        _clock.Now = Opening;
        var noticeReceiptId = await ConsentAsync(_first, first);
        await ParticipantAsync(_first, "startRefTest", new { token = first, noticeReceiptId });
        var page = await PageAsync(session);
        var locked = await ChangeAsync("rescheduleExamSession", session, page.GetProperty("version").GetInt64(),
            Opening.AddDays(1));
        Assert.Equal("REFTEST_SCHEDULE_CLOSED", locked.GetProperty("errorCode").GetString());

        var next = await PageAsync(session, Cursor(page));
        var sibling = Row(next).GetProperty("refTestId").GetString()!;
        var detail = await CallAsync(_staff, """
            query($id: ID!) { result: refTest(id: $id) { ... on RefTest { version canReschedule } } }
            """, new { id = sibling }, Grants.All);
        Assert.True(detail.GetProperty("canReschedule").GetBoolean());
        var version = detail.GetProperty("version").GetInt64();
        var later = Opening.AddDays(1);
        var preview = await ChangeAsync("rescheduleRefTest", sibling, version, later);
        Assert.True(preview.GetProperty("isOverride").GetBoolean());
        Assert.Equal(1, preview.GetProperty("deliveredCount").GetInt32());
        var fingerprint = preview.GetProperty("previewFingerprint").GetString()!;
        var saved = await ChangeAsync("rescheduleRefTest", sibling, version, later, fingerprint);
        Assert.True(saved.GetProperty("applied").GetBoolean());
        var stale = await ChangeAsync("rescheduleRefTest", sibling, version, later, fingerprint);
        Assert.Equal("REFTEST_SCHEDULE_CONFLICT", stale.GetProperty("errorCode").GetString());

        var updated = await WelcomeAsync(_second, second);
        Assert.Equal("WAITING", updated.GetProperty("availability").GetString());
        Assert.Equal(later, updated.GetProperty("opensAtUtc").GetDateTimeOffset());
        Assert.Equal(later.AddDays(7), updated.GetProperty("startBeforeUtc").GetDateTimeOffset());
        Assert.Equal(Opening, (await WelcomeAsync(_first, first)).GetProperty("opensAtUtc").GetDateTimeOffset());
        var refreshed = await PageAsync(session);
        Assert.Equal(Opening, DefaultOpening(refreshed));
        Assert.False(Row(refreshed).GetProperty("isScheduleOverride").GetBoolean());
        Assert.True(Row(await PageAsync(session, Cursor(refreshed))).GetProperty("isScheduleOverride").GetBoolean());
        await using var db = _clock.CreateDbContext();
        var audit = await db.AuditEvents.SingleAsync(e => e.Type == "RefTestScheduleChanged", Cancellation);
        using var change = JsonDocument.Parse(audit.Data!);
        Assert.True(change.RootElement.GetProperty("isOverride").GetBoolean());
        Assert.Equal(Opening.UtcDateTime, change.RootElement.GetProperty("old").GetProperty("opensAtUtc").GetDateTime());
        Assert.Equal(later.UtcDateTime, change.RootElement.GetProperty("new").GetProperty("opensAtUtc").GetDateTime());
        Assert.Equal(2, await db.Jobs.CountAsync(j => j.JobType == JobType.InvitationEmail, Cancellation));

        _clock.Now = Opening.AddMinutes(31);
        Assert.Single(await DueAsync(db));
        var timeout = await WelcomeAsync(_first, first);
        Assert.Equal("RefTestExpiredError", timeout.GetProperty("__typename").GetString());
        await ProcessAsync(JobType.RefTestExpiration, 1);
        await CheckPagesAsync(session, completed: 1, pending: 1);
        _clock.Now = later;
        Assert.Equal("READY", (await WelcomeAsync(_second, second)).GetProperty("availability").GetString());
        Assert.Equal(2, _mail.Links.Count);
    }

    [Fact]
    public async Task Rescheduling_one_sitting_at_cutoff_requires_live_authority_and_a_fresh_approval()
    {
        var input = SessionInput(1, Opening);
        // The spring clock change skips this local time in Brussels.
        input["schedule"]!["opensAt"] = "2031-03-30T02:30:00+01:00";
        await ExpectErrorAsync(_staff, Mutation("createExamSession", "examSessionReceipt { sessionId }"),
            new { input }, "REFTEST_SCHEDULE_INVALID", Grants.All);
        await _clock.AssertEmptyAsync();

        var other = await CreateAsync(Opening.AddDays(10), count: 1, mode: "AT_OPENING");
        var session = await CreateAsync(Opening, count: 1, needsApproval: true);
        var page = await PageAsync(session);
        Assert.Equal((await PageAsync(other)).GetProperty("titleId").GetString(), page.GetProperty("titleId").GetString());
        var standalone = await StaffMutationAsync("createRefTests", new
        {
            title = new { name = "Title" },
            users = new[] { new { firstName = Participant.FirstName, lastName = Participant.LastName, email = Participant.Email } },
            numberOfQuestions = 2, maxTimeInMinutes = 30, randomQuestionsForEachUser = false,
            sendAutomatedInvitations = false, schedule = Window(Opening, "DISABLED")
        }, "createRefTestsResult { successfullyCreated }");
        Assert.Equal(1, standalone.GetProperty("createRefTestsResult").GetProperty("successfullyCreated").GetInt32());
        await using var db = _clock.CreateDbContext();
        var manual = await db.RefTests.AsNoTracking().SingleAsync(t => t.ExamSessionEntryId == null, Cancellation);
        Assert.Equal(Cutoff.UtcDateTime, manual.StartBeforeUtc);
        Assert.False(await db.Jobs.AnyAsync(j => j.RefTestId == manual.Id, Cancellation));
        await ProcessAsync(JobType.InvitationEmail, 0);

        _clock.Now = Cutoff;
        var ids = new[] { Row(page).GetProperty("refTestId").GetString() };
        async Task<JsonElement> ApproveAsync() => (await StaffMutationAsync("approveRefTests", new { ids },
            "approveRefTestsResult { successfullyApproved errors { errorCode } }")).GetProperty("approveRefTestsResult");
        var failed = await ApproveAsync();
        Assert.Equal(0, failed.GetProperty("successfullyApproved").GetInt32());
        Assert.Equal("REFTEST_WINDOW_CLOSED", failed.GetProperty("errors")[0].GetProperty("errorCode").GetString());

        var version = page.GetProperty("version").GetInt64();
        var later = Cutoff.AddDays(1);
        var edit = Mutation("rescheduleExamSession", "scheduleChangePayload { applied }");
        var request = new { id = session, expectedVersion = version, schedule = Window(later) };
        await ExpectErrorAsync(_staff, edit, new { input = request }, "AUTH_NOT_AUTHORIZED",
            Grants.Create, Grants.CreateExamSession, Grants.ViewList, Grants.ViewExamSession);
        var review = await ChangeAsync("rescheduleExamSession", session, version, later);
        Assert.Equal(1, review.GetProperty("affectedCount").GetInt32());
        var previewFingerprint = review.GetProperty("previewFingerprint").GetString()!;
        _revoked = Grants.RescheduleExamSession;
        await ExpectErrorAsync(_staff, edit, new { input = new { request.id, request.expectedVersion, request.schedule, previewFingerprint } },
            "AUTH_NOT_AUTHORIZED", Grants.All);
        _revoked = null;
        Assert.False(await db.AuditEvents.AnyAsync(e => e.Type == "ExamSessionScheduleChanged", Cancellation));
        var editResult = await ChangeAsync("rescheduleExamSession", session, version, later, previewFingerprint);
        Assert.True(editResult.GetProperty("applied").GetBoolean());
        Assert.Equal(1, await db.AuditEvents.CountAsync(e => e.Type == "ExamSessionScheduleChanged", Cancellation));
        Assert.Equal(1, Summary(await PageAsync(session)).GetProperty("pendingApproval").GetInt32());
        Assert.Equal(Opening.AddDays(10), DefaultOpening(await PageAsync(other)));
        await ProcessAsync(JobType.InvitationEmail, 0);

        _clock.Now = later.AddHours(1);
        Assert.Equal(1, (await ApproveAsync()).GetProperty("successfullyApproved").GetInt32());
        _mail.Opening = later;
        await ProcessAsync(JobType.InvitationEmail, 1);
        var welcome = await WelcomeAsync(_first, _mail.Links.Values.Single());
        Assert.Equal("READY", welcome.GetProperty("availability").GetString());
        Assert.Equal(later.AddDays(7), welcome.GetProperty("startBeforeUtc").GetDateTimeOffset());
        Assert.Equal(0, Summary(await PageAsync(other)).GetProperty("deliveredCount").GetInt32());
    }

    private static object Window(DateTimeOffset opening, string mode = "AS_SOON_AS_ELIGIBLE") =>
        new { mode, timeZoneId = Zone, opensAt = opening.ToOffset(TimeSpan.FromHours(1)), validity = "PT604800S" };

    private static JsonObject SessionInput(int count, DateTimeOffset opening, string mode = "AS_SOON_AS_ELIGIBLE")
    {
        var input = JsonSerializer.SerializeToNode(ExamSessionMutationHost.CreateInput(count))!.AsObject();
        input["schedule"] = JsonSerializer.SerializeToNode(Window(opening, mode));
        foreach (var row in input["rows"]!.AsArray())
            row!["email"] = $"{Guid.NewGuid():N}@example.invalid";
        return input;
    }

    private async Task<Guid> CreateAsync(DateTimeOffset opening, int count = 2,
        string mode = "AS_SOON_AS_ELIGIBLE", bool needsApproval = false)
    {
        string[] grants = needsApproval ? [Grants.Create, Grants.CreateExamSession] : [Grants.All];
        var result = await CallAsync(_staff, Mutation("createExamSession", "examSessionReceipt { sessionId accepted }"),
            new { input = SessionInput(count, opening, mode) }, grants);
        var receipt = result.GetProperty("examSessionReceipt");
        Assert.Equal(count, receipt.GetProperty("accepted").GetInt32());
        return Guid.Parse(receipt.GetProperty("sessionId").GetString()!);
    }

    private const string RosterQuery = """
        query($id: UUID!, $after: String) {
          result: examSession(id: $id) {
            titleId version settings { schedule { opensAtUtc } }
            roster(first: 1, after: $after) {
              pageInfo { endCursor hasNextPage }
              summary { rosterCount pendingApproval pending completed expired deliveredCount }
              nodes { id refTestId isScheduleOverride }
            }
          }
        }
        """;

    private Task<JsonElement> PageAsync(Guid id, string? after = null) =>
        CallAsync(_staff, RosterQuery, new { id, after }, Grants.All);

    private static JsonElement Row(JsonElement page) => Assert.Single(page.GetProperty("roster").GetProperty("nodes").EnumerateArray());
    private static JsonElement Summary(JsonElement page) => page.GetProperty("roster").GetProperty("summary");
    private static DateTimeOffset DefaultOpening(JsonElement page) =>
        page.GetProperty("settings").GetProperty("schedule").GetProperty("opensAtUtc").GetDateTimeOffset();

    private static string Cursor(JsonElement page)
    {
        var info = page.GetProperty("roster").GetProperty("pageInfo");
        Assert.True(info.GetProperty("hasNextPage").GetBoolean());
        return info.GetProperty("endCursor").GetString()!;
    }

    private async Task CheckPagesAsync(Guid session, int completed, int expired = 0, int pending = 0)
    {
        var first = await PageAsync(session);
        var next = await PageAsync(session, Cursor(first));
        Assert.NotEqual(Row(first).GetProperty("id").GetString(), Row(next).GetProperty("id").GetString());
        Assert.False(next.GetProperty("roster").GetProperty("pageInfo").GetProperty("hasNextPage").GetBoolean());
        var totals = Summary(first);
        Assert.Equal(totals.GetRawText(), Summary(next).GetRawText());
        Assert.Equal(2, totals.GetProperty("rosterCount").GetInt32());
        Assert.Equal(2, totals.GetProperty("deliveredCount").GetInt32());
        Assert.Equal(completed, totals.GetProperty("completed").GetInt32());
        Assert.Equal(expired, totals.GetProperty("expired").GetInt32());
        Assert.Equal(pending, totals.GetProperty("pending").GetInt32());
    }

    private async Task<JsonElement> ChangeAsync(string operation, object id, long expectedVersion,
        DateTimeOffset opening, string? previewFingerprint = null)
    {
        var change = await StaffMutationAsync(operation, new { id, expectedVersion, schedule = Window(opening), previewFingerprint },
            "scheduleChangePayload { applied errorCode affectedCount deliveredCount isOverride previewFingerprint }");
        return change.GetProperty("scheduleChangePayload");
    }

    private Task<JsonElement> StaffMutationAsync(string operation, object input, string fields) =>
        CallAsync(_staff, Mutation(operation, fields), new { input }, Grants.All);

    private static string Mutation(string operation, string fields) => $$"""
        mutation($input: {{char.ToUpperInvariant(operation[0]) + operation[1..]}}Input!) {
          result: {{operation}}(input: $input) { {{fields}} }
        }
        """;

    private static Task<JsonElement> WelcomeAsync(HttpClient client, string token) =>
        CallAsync(client, $$"""
            query($token: String!) {
              result: refTestByToken(token: $token) { __typename ... on ParticipantRefTest { {{ParticipantFields}} } }
            }
            """, new { token });

    private static async Task<string> ExchangeAsync(HttpClient client, string token)
    {
        var result = await CallAsync(client, Mutation("createRefTestSession", "participantSessionDto { sessionToken }"),
            new { input = new { token } });
        return result.GetProperty("participantSessionDto").GetProperty("sessionToken").GetString()!;
    }

    private async Task<Guid> ConsentAsync(HttpClient client, string token)
    {
        await using var db = _clock.CreateDbContext();
        await PrivacyNoticeTestData.EnsurePublishedAsync(db, _clock.Now.UtcDateTime);
        var input = await PrivacyNoticeTestData.OfferedChoiceAsync(client, token);
        var accepted = await CallAsync(client,
            Mutation("acceptPrivacyNotice", "participantRefTest { noticeReceiptId " + ParticipantFields + " }"),
            new { input });
        var participant = accepted.GetProperty("participantRefTest");
        Assert.Equal(JsonValueKind.Object, participant.ValueKind);
        return Guid.Parse(participant.GetProperty("noticeReceiptId").GetString()!);
    }

    private static async Task<JsonElement> ParticipantAsync(HttpClient client, string operation, object input)
    {
        var result = await CallAsync(client, Mutation(operation, "participantRefTest { " + ParticipantFields + " }"),
            new { input });
        var participant = result.GetProperty("participantRefTest");
        Assert.Equal(JsonValueKind.Object, participant.ValueKind);
        return participant;
    }

    private static async Task DeniedStartAsync(HttpClient client, string token, Guid noticeReceiptId, string expected)
    {
        var result = await CallAsync(client, Mutation("startRefTest", "participantRefTest { startedAt } errors { __typename }"),
            new { input = new { token, noticeReceiptId } });
        Assert.Equal(JsonValueKind.Null, result.GetProperty("participantRefTest").ValueKind);
        Assert.Equal(expected, Assert.Single(result.GetProperty("errors").EnumerateArray()).GetProperty("__typename").GetString());
    }

    private static async Task<JsonElement> CallAsync(HttpClient client, string query, object variables, params string[] permissions)
    {
        using var result = await ExecuteGraphQlWithVariablesAsync(client, query, variables, Cancellation, permissions);
        Assert.Empty(GraphQlErrors(result).Select(ErrorCode));
        return result.RootElement.GetProperty("data").GetProperty("result").Clone();
    }

    private static async Task ExpectErrorAsync(HttpClient client, string query, object variables, string code, params string[] permissions)
    {
        using var result = await ExecuteGraphQlWithVariablesAsync(client, query, variables, Cancellation, permissions);
        Assert.Contains(code, GraphQlErrors(result).Select(ErrorCode));
        Assert.False(result.RootElement.TryGetProperty("data", out var data) && data.ValueKind != JsonValueKind.Null
            && data.GetProperty("result").ValueKind != JsonValueKind.Null);
    }

    private static string? ErrorCode(JsonElement error) =>
        error.TryGetProperty("extensions", out var extensions) && extensions.TryGetProperty("code", out var code)
            ? code.GetString() : "GraphQL execution error";

    private Task<List<Guid>> DueAsync(RefTestManagementContext db) =>
        db.RefTests.Where(RefTestExpirationQueries.IsDueForExpiration(_clock.Now.UtcDateTime, TimeSpan.FromDays(7)))
            .Select(t => t.Id).ToListAsync(Cancellation);

    private async Task ProcessAsync(JobType type, int expected)
    {
        await using var scan = _clock.CreateDbContext();
        var queue = new EfJobQueueStore(scan, NullLogger<EfJobQueueStore>.Instance, _clock);
        var due = await queue.GetReadyJobIdsAsync(_clock.Now.UtcDateTime, 3, 100, Cancellation);
        // Approval notifications are a different worker path. Only run the requested job type.
        var ids = await scan.Jobs.Where(j => due.Contains(j.Id) && j.JobType == type)
            .Select(j => j.Id).ToListAsync(Cancellation);
        Assert.Equal(expected, ids.Count);
        foreach (var id in ids)
        {
            await using var scope = _app.Services.CreateAsyncScope();
            var services = scope.ServiceProvider;
            var worker = services.GetRequiredService<EfJobQueueStore>();
            var job = await worker.ClaimJobAsync(id, 3, TimeSpan.FromMinutes(1), Cancellation);
            Assert.NotNull(job);
            Assert.Null(await queue.ClaimJobAsync(id, 3, TimeSpan.FromMinutes(1), Cancellation));
            services.GetRequiredService<JobExecutionContext>().CurrentJobId = id;
            await services.GetRequiredKeyedService<IJobHandler>(type).HandleAsync(job, Cancellation);
            Assert.Equal(JobStatus.Processing, job.Status);
            job.MarkAsCompleted(_clock.Now.UtcDateTime);
            await services.GetRequiredService<RefTestManagementContext>().SaveChangesAsync(Cancellation);
        }
    }

    private async Task<(string First, string Second)> LinksAsync(Guid session)
    {
        Assert.Equal(2, _mail.Links.Count);
        var page = await PageAsync(session);
        var next = await PageAsync(session, Cursor(page));
        await using var db = _clock.CreateDbContext();
        var attempts = await db.RefTests.AsNoTracking().ToDictionaryAsync(t => t.ExamSessionEntryId!.Value, Cancellation);
        string Link(JsonElement roster)
        {
            var attempt = attempts[Guid.Parse(Row(roster).GetProperty("id").GetString()!)];
            Assert.Equal(_clock.Now.UtcDateTime, attempt.InvitationSentAt);
            var token = _mail.Links[Guid.Parse(attempt.Email.Split('@')[0])];
            Assert.True(RefTest.HashToken(token) == attempt.Token);
            return token;
        }

        return (Link(page), Link(next));
    }

    public Task<bool> HasPermissionAsync(ClaimsPrincipal user, string requiredPermission,
        CancellationToken cancellationToken = default) => Task.FromResult(requiredPermission != _revoked);

    public async ValueTask InitializeAsync()
    {
        var protection = new EphemeralDataProtectionProvider();
        var questions = DispatchProxy.Create<IIhfRulesQuestionsService, ServiceProxy>();
        ((ServiceProxy)(object)questions).Call = (method, args) =>
        {
            switch (method)
            {
                case nameof(IIhfRulesQuestionsService.GetRandomQuestionIdsAsync):
                    return Task.FromResult(new List<string> { "q1", "q2" });
                case nameof(IIhfRulesQuestionsService.GetQuestionsByIdAsync):
                    _questionReads++;
                    return Task.FromResult(((IReadOnlyList<string>)args[0]!).Select(id =>
                        new Question(id, new Dictionary<string, string>(),
                            [new Answer("a1", new Dictionary<string, string>()) { IsCorrect = true }])).ToList());
                case nameof(IIhfRulesQuestionsService.CalculateScoreAsync):
                    return Task.FromResult(new ScoreCalculation(1, 1, 2, 2, 50, [], []));
                default:
                    throw new NotSupportedException(method);
            }
        };
        var subscriptions = DispatchProxy.Create<IRefTestSubscriptionService, ServiceProxy>();
        ((ServiceProxy)(object)subscriptions).Call = (method, _) =>
        {
            if (method == nameof(IRefTestSubscriptionService.PublishRefTestStartedAsync))
                _starts++;
            return Task.CompletedTask;
        };

        _app = await StartApiTestServerAsync(_clock, services =>
        {
            services.AddSingleton<IDataProtectionProvider>(protection);
            services.AddSingleton<ILivePermissionVerifier>(this);
            services.AddSingleton<TimeProvider>(_clock);
            services.AddSingleton(new RefTestExpirationConfiguration());
            services.AddScoped(_ => FeatureCreationTests.Access());
            services.AddSingleton(new ScoreConfiguration());
            services.AddSingleton(new PrivacyConfiguration { NoticeVersion = "v1" });
            services.AddSingleton<IRefTestSessionTokenService>(new RefTestSessionTokenService(protection, _clock));
            services.AddScoped(_ => _clock.CreateDbContext());
            services.AddScoped<IPrivacyNoticeAcceptanceUnitOfWork, EfPrivacyNoticeAcceptanceUnitOfWork>();
            services.AddSingleton(questions);
            services.AddSingleton(subscriptions);
            services.AddExamSessionServices();
            // This scheduling host supplies only the dependencies of the two queues it drains.
            // Validate these real handlers on startup even in a Development environment.
            services.AddKeyedScoped<IJobHandler, InvitationEmailJobHandler>(JobType.InvitationEmail);
            services.AddKeyedScoped<IJobHandler, RefTestExpirationJobHandler>(JobType.RefTestExpiration);
            services.AddScoped<IJobEnqueueService, JobEnqueueService>();
            services.AddScoped<EfJobQueueStore>();
            services.AddScoped<JobExecutionContext>();
            services.AddSingleton(new EmailConfiguration
            {
                BaseUrl = "https://app.example.invalid", BrevoApiUrl = "https://mail.example.invalid",
                BrevoApiKey = Guid.NewGuid().ToString("N")
            });
            services.AddSingleton(_ => new HttpClient(_mail));
            services.AddScoped<IEmailService>(sp => new EmailService(NullLogger<EmailService>.Instance,
                sp.GetRequiredService<EmailConfiguration>(), LanguageConfiguration.CreateDefault(),
                DispatchProxy.Create<IRefTestResultsPdfService, ServiceProxy>(), new EmailTemplateService(new EmptyLogo()),
                new TranslationService(), sp.GetRequiredService<HttpClient>(), sp.GetRequiredService<JobExecutionContext>()));
        });
        _staff = _app.GetTestClient();
        _first = _app.GetTestClient();
        _second = _app.GetTestClient();
    }

    public async ValueTask DisposeAsync()
    {
        _staff.Dispose();
        _first.Dispose();
        _second.Dispose();
        await _app.DisposeAsync();
        _clock.Dispose();
    }

    private sealed class EmptyLogo : ILogoService
    {
        public Task<byte[]?> GetLogoBytesAsync(CancellationToken cancellationToken = default) => Task.FromResult<byte[]?>(null);
        public Task<string> GetLogoAsBase64Async(CancellationToken cancellationToken = default) => Task.FromResult(string.Empty);
    }

    /// <summary>Extract ephemeral links from the rendered provider request. Never retain addresses or the body.</summary>
    private sealed class CapturedMail : HttpMessageHandler
    {
        internal DateTimeOffset Opening { get; set; } = ExamScheduleWorkflowTests.Opening;
        internal Dictionary<Guid, string> Links { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            using var json = JsonDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
            var body = json.RootElement;
            Assert.Equal(JsonValueKind.Null, body.GetProperty("scheduledAt").ValueKind);
            var recipient = body.GetProperty("to").EnumerateArray().Single().GetProperty("email").GetString()!;
            var html = WebUtility.HtmlDecode(body.GetProperty("htmlContent").GetString()!);
            var window = new RefTestWindow(Opening.UtcDateTime, Opening.AddDays(7).UtcDateTime, Zone);
            string? invitation = null;
            foreach (var language in new[] { "en", "nl", "fr", "de" })
            {
                // Use booleans so assertion failures cannot print the message or fragment.
                Assert.True(html.Contains(window.Format(window.OpensAtUtc, language), StringComparison.Ordinal));
                Assert.True(html.Contains(window.Format(window.StartBeforeUtc, language), StringComparison.Ordinal));
                var prefix = $"href='https://app.example.invalid/ref-test?lang={language}#";
                var index = html.IndexOf(prefix, StringComparison.Ordinal);
                Assert.True(index >= 0);
                var start = index + prefix.Length;
                var token = Uri.UnescapeDataString(html[start..html.IndexOf('\'', start)]);
                invitation ??= token;
                Assert.True(invitation == token);
            }
            Assert.True(Links.TryAdd(Guid.Parse(recipient.Split('@')[0]), invitation!));
            return new HttpResponseMessage(HttpStatusCode.Accepted);
        }
    }
}
