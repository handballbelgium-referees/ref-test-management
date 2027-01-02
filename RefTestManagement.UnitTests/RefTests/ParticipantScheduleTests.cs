using System.Reflection;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionFixture;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>Exercise the public GraphQL schema without a staff identity or a browser clock.</summary>
public sealed class ParticipantScheduleTests : IAsyncLifetime
{
    private static readonly DateTimeOffset Opening = new(2031, 2, 11, 8, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Cutoff = Opening.AddDays(7);
    private readonly ExamSessionFixture _fixture = new() { Now = Opening.AddDays(-10) };
    private readonly List<string> _published = [];
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private int _questionCalls;
    private string? _noticeReceiptId;

    private const string Fields = """
        noticeReceiptId
        availability serverTimeUtc opensAtUtc startBeforeUtc timeZoneId maxTimeInMinutes scoreAvailability reviewAvailability
        startedAt currentQuestionIndex selectedAnswerIds questionScore scoringOutcome passingPercentage percentage
        questions { id answers { id isCorrect } }
        """;

    public async ValueTask InitializeAsync()
    {
        var protection = new EphemeralDataProtectionProvider();
        var questions = DispatchProxy.Create<IIhfRulesQuestionsService, ServiceProxy>();
        ((ServiceProxy)(object)questions).Call = (method, args) =>
        {
            _questionCalls++;
            return method switch
            {
                nameof(IIhfRulesQuestionsService.GetQuestionsByIdAsync) => Task.FromResult(
                    ((IReadOnlyList<string>)args[0]!).Select(id => new Question(id, new Dictionary<string, string>(),
                        [new Answer("a1", new Dictionary<string, string>()) { IsCorrect = true }])).ToList()),
                nameof(IIhfRulesQuestionsService.CalculateScoreAsync) =>
                    Task.FromResult(new ScoreCalculation(1, 1, 2, 2, 50, [], [])),
                _ => throw new NotSupportedException(method)
            };
        };
        var subscriptions = DispatchProxy.Create<IRefTestSubscriptionService, ServiceProxy>();
        ((ServiceProxy)(object)subscriptions).Call = (method, _) =>
        {
            _published.Add(method);
            return Task.CompletedTask;
        };
        _app = await StartApiTestServerAsync(_fixture, services =>
        {
            services.AddSingleton<TimeProvider>(_fixture);
            services.AddSingleton(new RefTestExpirationConfiguration());
            services.AddSingleton(new PrivacyConfiguration { NoticeVersion = "v1" });
            services.AddSingleton(new EmailConfiguration());
            services.AddSingleton<IRefTestSessionTokenService>(new RefTestSessionTokenService(protection, _fixture));
            services.AddScoped(_ => _fixture.CreateDbContext());
            services.AddScoped<IPrivacyNoticeAcceptanceUnitOfWork, EfPrivacyNoticeAcceptanceUnitOfWork>();
            services.AddScoped<IJobEnqueueService>(sp => new JobEnqueueService(
                sp.GetRequiredService<RefTestManagementContext>(), new RefTestInvitationTokenProtection(protection),
                NullLogger<JobEnqueueService>.Instance, _fixture));
            services.AddSingleton(questions);
            services.AddSingleton(subscriptions);
        });
        _client = _app.GetTestClient();
    }

    [Fact]
    public async Task Early_visit_discloses_no_questions_or_timer_and_the_original_link_starts_at_opening()
    {
        var link = await CreateScheduledAsync();
        AssertWelcome(await WelcomeAsync(link), "WAITING");
        var choice = await PrivacyNoticeTestData.OfferedChoiceAsync(_client, link, "fr");
        var consent = await MutateAsync("acceptPrivacyNotice", choice);
        AssertWelcome(consent.GetProperty("participantRefTest"), "WAITING");
        _noticeReceiptId = consent.GetProperty("participantRefTest").GetProperty("noticeReceiptId").GetString();
        Assert.NotNull(_noticeReceiptId);
        var early = await ExchangeAsync(link);
        foreach (var credential in new[] { link, early })
        {
            AssertWelcome(await WelcomeAsync(credential), "WAITING");
            AssertError(await StartAsync(credential), "RefTestValidationError");
        }

        _fixture.Now = Opening.AddSeconds(-1);
        AssertError(await StartAsync(link), "RefTestValidationError");
        Assert.Equal("RefTestNotFoundError", TypeName(await WelcomeAsync(early)));
        _fixture.Now = Opening;
        AssertWelcome(await WelcomeAsync(link), "READY");
        AssertError(await StartAsync(early), "RefTestNotFoundError");
        await AssertNoStartAsync();

        var started = (await StartAsync(link)).GetProperty("participantRefTest");
        Assert.Equal("RUNNING", started.GetProperty("availability").GetString());
        AssertNoResult(started);
        Assert.Equal(Opening, started.GetProperty("startedAt").GetDateTimeOffset());
        Assert.Equal(2, started.GetProperty("questions").GetArrayLength());
        Assert.Equal(1, _questionCalls);
        Assert.Equal(nameof(IRefTestSubscriptionService.PublishRefTestStartedAsync), Assert.Single(_published));
        await using var db = _fixture.CreateDbContext();
        Assert.Equal(Opening.UtcDateTime, (await db.ExamSessions.SingleAsync(Cancellation)).RosterLockedAtUtc);
    }

    [Fact]
    public async Task Direct_requests_at_cutoff_cannot_start_even_before_the_expiration_worker_runs()
    {
        var link = await CreateScheduledAsync(accept: true);
        _fixture.Now = Cutoff.AddSeconds(-1);
        var browser = await ExchangeAsync(link);
        AssertWelcome(await WelcomeAsync(browser), "READY");
        _fixture.Now = Cutoff;
        foreach (var credential in new[] { browser, link })
            Assert.Equal("RefTestExpiredError", TypeName(await WelcomeAsync(credential)));
        foreach (var credential in new[] { browser, link })
            AssertError(await StartAsync(credential), "RefTestExpiredError");
        AssertWelcome(await WelcomeAsync(link), "CLOSED");
        await AssertNoStartAsync();
        Assert.Equal(nameof(IRefTestSubscriptionService.PublishRefTestExpiredAsync), Assert.Single(_published));
    }

    [Fact]
    public async Task Running_attempt_resumes_with_no_answers_then_saves_and_finishes_after_extension()
    {
        var link = await CreateScheduledAsync(accept: true);
        var start = Cutoff.AddSeconds(-1);
        _fixture.Now = start;
        var browser = await ExchangeAsync(link);
        Assert.Equal(start, (await StartAsync(browser)).GetProperty("participantRefTest")
            .GetProperty("startedAt").GetDateTimeOffset());
        _fixture.Now = Cutoff.AddMinutes(1);
        _noticeReceiptId = null; // A running exam resumes independently of the original Start click.
        var resume = (await StartAsync(link)).GetProperty("participantRefTest");
        Assert.Equal("RUNNING", resume.GetProperty("availability").GetString());
        AssertNoResult(resume);
        Assert.Equal(start, resume.GetProperty("startedAt").GetDateTimeOffset());
        Assert.Empty(resume.GetProperty("selectedAnswerIds").EnumerateArray());
        Assert.Single(_published);

        await using (var db = _fixture.CreateDbContext())
        {
            (await db.RefTests.SingleAsync(Cancellation)).ExtendTime(10);
            await db.SaveChangesAsync(Cancellation);
        }
        _fixture.Now = start.AddMinutes(35);
        var extended = await WelcomeAsync(browser);
        Assert.Equal("RUNNING", extended.GetProperty("availability").GetString());
        Assert.Equal(40, extended.GetProperty("maxTimeInMinutes").GetInt32());
        var saved = await MutateAsync("saveRefTestProgress",
            new { token = browser, currentQuestionIndex = 1, selectedAnswerIds = new[] { "a1" }, language = "en" });
        Assert.Equal(1, saved.GetProperty("participantRefTest").GetProperty("currentQuestionIndex").GetInt32());

        // The grace period is for in-flight answers, never another minute of exam access.
        _fixture.Now = start.AddMinutes(40);
        var calls = _questionCalls;
        AssertError(await StartAsync(browser), "RefTestExpiredError");
        var timedOut = await WelcomeAsync(link);
        Assert.Equal("CLOSED", timedOut.GetProperty("availability").GetString());
        AssertNoResult(timedOut);
        Assert.Empty(timedOut.GetProperty("questions").EnumerateArray());
        Assert.Equal(calls, _questionCalls);
        _fixture.Now = start.AddMinutes(40).AddSeconds(59);
        var result = await MutateAsync("completeRefTest",
            new { token = browser, selectedAnswerIds = new[] { "a1" }, language = "en" });
        var completed = result.GetProperty("participantRefTest");
        Assert.Equal("COMPLETED", completed.GetProperty("availability").GetString());
        Assert.Equal(1, completed.GetProperty("questionScore").GetInt32());
        foreach (var view in new[] { completed, await WelcomeAsync(link), await WelcomeAsync(browser) })
        {
            Assert.Equal("RELEASED", view.GetProperty("scoreAvailability").GetString());
            Assert.Equal("PENDING", view.GetProperty("reviewAvailability").GetString());
            Assert.Empty(view.GetProperty("questions").EnumerateArray());
            Assert.Empty(view.GetProperty("selectedAnswerIds").EnumerateArray());
            Assert.Equal(JsonValueKind.Null, view.GetProperty("currentQuestionIndex").ValueKind);
            Assert.Equal(50d, view.GetProperty("percentage").GetDouble());
            Assert.Equal(80, view.GetProperty("passingPercentage").GetInt32());
            Assert.Equal("FAILED", view.GetProperty("scoringOutcome").GetString());
        }
        // Only the grading call was needed. Review waits for the committed close.
        Assert.Equal(calls + 1, _questionCalls);
    }

    [Fact]
    public async Task Legacy_zero_score_has_an_unknown_verdict_on_revisit()
    {
        await using var db = _fixture.CreateDbContext();
        var now = _fixture.Now.UtcDateTime;
        var title = RefTestTitle.Create("Legacy scoring");
        var attempt = RefTest.Create(title.Id, Participant.FirstName, Participant.LastName, Participant.Email,
            1, 30, ["q"], false, false, now: now);
        attempt.AcceptPrivacyNotice("v1", now);
        attempt.Start("v1", now);
        attempt.Complete(0, 0, 1, 0, [], ["q"], [], now: now);
        attempt.AdoptPublication(RefTestPublicationDefaults.Adopt(false, true, now),
            new PublicationState(Guid.NewGuid(), new PublicationStamp(now, PublicationTrigger.Adoption, null)),
            needsReview: true);
        db.AddRange(title, attempt);
        await db.SaveChangesAsync(Cancellation);

        var result = await WelcomeAsync(attempt.GetIssuedToken());
        Assert.Equal("RELEASED", result.GetProperty("scoreAvailability").GetString());
        Assert.Equal("PENDING", result.GetProperty("reviewAvailability").GetString());
        Assert.Empty(result.GetProperty("questions").EnumerateArray());
        Assert.Equal(0d, result.GetProperty("percentage").GetDouble());
        Assert.Equal(JsonValueKind.Null, result.GetProperty("passingPercentage").ValueKind);
        Assert.Equal("POLICY_UNKNOWN", result.GetProperty("scoringOutcome").GetString());
    }

    [Fact]
    public async Task An_overdue_running_attempt_cannot_be_resumed_while_awaiting_the_sweep()
    {
        var link = await CreateScheduledAsync(accept: true);
        _fixture.Now = Opening;
        await StartAsync(link);
        var calls = _questionCalls;
        _fixture.Now = Opening.AddMinutes(30).Add(RefTestExpirationRules.DeadlineGrace);
        AssertError(await StartAsync(link), "RefTestExpiredError");
        Assert.Equal("RefTestExpiredError", TypeName(await WelcomeAsync(link)));
        Assert.Equal(calls, _questionCalls);
        Assert.Single(_published);
    }

    [Fact]
    public async Task Withdrawn_invalid_and_unapproved_credentials_reveal_no_availability()
    {
        var link = await CreateScheduledAsync(accept: true);
        var browser = await ExchangeAsync(link);
        await using var db = _fixture.CreateDbContext();
        var attempt = await db.RefTests.SingleAsync(Cancellation);
        attempt.Anonymize(_fixture.Now.UtcDateTime);
        var unapproved = RefTest.Create(attempt.TitleId, Participant.FirstName, Participant.LastName, Participant.Email,
            1, 30, ["q"], false, false, requiresApproval: true, now: _fixture.Now.UtcDateTime);
        var pendingLink = unapproved.GetIssuedToken();
        db.Add(unapproved);
        await db.SaveChangesAsync(Cancellation);

        async Task AssertUnavailableAsync(string credential)
        {
            Assert.Equal("RefTestNotFoundError", TypeName(await WelcomeAsync(credential)));
            AssertError(await StartAsync(credential), "RefTestNotFoundError");
            AssertError(await MutateAsync("acceptPrivacyNotice", new { token = credential, noticeVersion = "v1" }),
                "RefTestNotFoundError");
        }
        foreach (var credential in new[] { link, browser, pendingLink, new string('0', link.Length) })
            await AssertUnavailableAsync(credential);

        unapproved.Reject("Unavailable");
        await db.SaveChangesAsync(Cancellation);
        await AssertUnavailableAsync(pendingLink);
        Assert.Empty(_published);
        Assert.Equal(0, _questionCalls);
        Assert.False(await db.RefTests.AnyAsync(t => t.StartedAt != null, Cancellation));
    }

    private async Task<string> CreateScheduledAsync(bool accept = false)
    {
        var request = new RefTestScheduleRequest(InvitationMode.AsSoonAsEligible, "Europe/Brussels",
            Opening.ToOffset(TimeSpan.FromHours(1)));
        var command = Create(1);
        await _fixture.Handler().HandleAsync(command with { Setup = command.Setup with { Schedule = request } }, Cancellation);
        await using var db = _fixture.CreateDbContext();
        await PrivacyNoticeTestData.EnsurePublishedAsync(db, _fixture.Now.UtcDateTime);
        var attempt = await db.RefTests.SingleAsync(Cancellation);
        attempt.RegenerateToken();
        await db.SaveChangesAsync(Cancellation);
        if (accept)
            _noticeReceiptId = (await PrivacyNoticeTestData.ConfirmAsync(db, attempt, _fixture.Now.UtcDateTime)).ToString("D");
        return attempt.GetIssuedToken();
    }

    private async Task<JsonElement> RequestAsync(string query, object variables)
    {
        using var result = await ExecuteGraphQlWithVariablesAsync(_client, query, variables, Cancellation);
        Assert.Empty(GraphQlErrors(result));
        return result.RootElement.GetProperty("data").GetProperty("mine").Clone();
    }

    private Task<JsonElement> WelcomeAsync(string token) => RequestAsync($$"""
        query($token: String!) {
          mine: refTestByToken(token: $token) {
            __typename
            ... on ParticipantRefTest { {{Fields}} }
          }
        }
        """, new { token });

    private async Task<string> ExchangeAsync(string token)
    {
        var result = await RequestAsync("""
            mutation($input: CreateRefTestSessionInput!) {
              mine: createRefTestSession(input: $input) { participantSessionDto { sessionToken } }
            }
            """, new { input = new { token } });
        return result.GetProperty("participantSessionDto").GetProperty("sessionToken").GetString()!;
    }

    private Task<JsonElement> StartAsync(string token) =>
        MutateAsync("startRefTest", new { token, noticeReceiptId = _noticeReceiptId });

    private Task<JsonElement> MutateAsync(string operation, object input)
    {
        var inputType = char.ToUpperInvariant(operation[0]) + operation[1..] + "Input";
        return RequestAsync($$"""
            mutation($input: {{inputType}}!) {
              mine: {{operation}}(input: $input) {
                participantRefTest { {{Fields}} }
                errors { __typename }
              }
            }
            """, new { input });
    }

    private static string? TypeName(JsonElement value) => value.GetProperty("__typename").GetString();

    private static void AssertError(JsonElement result, string type)
    {
        Assert.Equal(JsonValueKind.Null, result.GetProperty("participantRefTest").ValueKind);
        Assert.Equal(type, TypeName(Assert.Single(result.GetProperty("errors").EnumerateArray())));
    }

    private void AssertWelcome(JsonElement view, string expected)
    {
        Assert.Equal(expected, view.GetProperty("availability").GetString());
        Assert.Equal(_fixture.Now, view.GetProperty("serverTimeUtc").GetDateTimeOffset());
        Assert.Equal(Opening, view.GetProperty("opensAtUtc").GetDateTimeOffset());
        Assert.Equal(Cutoff, view.GetProperty("startBeforeUtc").GetDateTimeOffset());
        Assert.Equal("Europe/Brussels", view.GetProperty("timeZoneId").GetString());
        Assert.Equal(30, view.GetProperty("maxTimeInMinutes").GetInt32());
        Assert.Equal(JsonValueKind.Null, view.GetProperty("startedAt").ValueKind);
        Assert.Empty(view.GetProperty("questions").EnumerateArray());
        Assert.Empty(view.GetProperty("selectedAnswerIds").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, view.GetProperty("questionScore").ValueKind);
        AssertNoResult(view);
    }

    private static void AssertNoResult(JsonElement view)
    {
        Assert.Equal("UNAVAILABLE", view.GetProperty("scoreAvailability").GetString());
        Assert.Equal("UNAVAILABLE", view.GetProperty("reviewAvailability").GetString());
        Assert.Equal(JsonValueKind.Null, view.GetProperty("scoringOutcome").ValueKind);
        Assert.Equal(JsonValueKind.Null, view.GetProperty("passingPercentage").ValueKind);
        Assert.Equal(JsonValueKind.Null, view.GetProperty("percentage").ValueKind);
    }

    private async Task AssertNoStartAsync()
    {
        Assert.Equal(0, _questionCalls);
        Assert.DoesNotContain(nameof(IRefTestSubscriptionService.PublishRefTestStartedAsync), _published);
        await using var db = _fixture.CreateDbContext();
        Assert.Null((await db.ExamSessions.SingleAsync(Cancellation)).RosterLockedAtUtc);
        Assert.Null((await db.RefTests.SingleAsync(Cancellation)).StartedAt);
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        _fixture.Dispose();
    }
}
