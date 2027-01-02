using System.Reflection;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Interceptors;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Data.Sqlite;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using static Handball.Belgium.RefTestManagement.UnitTests.AuthorizationSchemaTests;
using static Handball.Belgium.RefTestManagement.UnitTests.ExamSessionFixture;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>Inspect anonymous GraphQL responses and question-bank calls independently of browser rendering.</summary>
public sealed class ParticipantPublicationTests : IAsyncLifetime
{
    private static readonly DateTime Start = new(2031, 2, 1, 8, 0, 0, DateTimeKind.Utc);
    private static readonly string[] Selected = ["q1-right"];
    private const string Fields = """
        id status availability scoreAvailability reviewAvailability numberOfQuestions noticeOfferRevision noticeReceiptId
        currentQuestionIndex selectedAnswerIds questionScore questionTotal answerScore answerTotal
        points: percentage passingPercentage scoringOutcome resultsSent
        questions {
          id number phrase
          answers { ... on ParticipantAnswer { id number phrase key: isCorrect } }
        }
        """;
    private readonly ParticipantFixture _fixture = new() { Now = Start };
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private int _grades;
    private int _loads;
    private int _reviewLoads;
    private string? _fault;

    public async ValueTask InitializeAsync()
    {
        var protection = new EphemeralDataProtectionProvider();
        var questions = DispatchProxy.Create<IIhfRulesQuestionsService, ServiceProxy>();
        ((ServiceProxy)(object)questions).Call = (method, args) =>
        {
            if (method == nameof(IIhfRulesQuestionsService.CalculateScoreAsync))
            {
                Interlocked.Increment(ref _grades);
                return Task.FromResult(new ScoreCalculation(1, 1, 2, 2, 50, ["q2"], []));
            }
            Assert.Equal(nameof(IIhfRulesQuestionsService.GetQuestionsByIdAsync), method);
            var review = (bool)args[2]!;
            Interlocked.Increment(ref _loads);
            if (review)
                Interlocked.Increment(ref _reviewLoads);
            Assert.Equal(review, (bool)args[1]!);
            Assert.False((bool)args[3]!);
            if (_fault == "offline")
                throw new RulesQuestionsUnavailableException("Synthetic outage", new HttpRequestException());
            var items = ((IReadOnlyList<string>)args[0]!).Select(QuestionFor).ToList();
            if (_fault == "missing question")
                items.RemoveAt(0);
            if (_fault == "missing answer")
                items.Single(q => q.Id == "q1").Answers.RemoveAll(a => a.Id == Selected[0]);
            if (_fault == "missing phrase")
                items[0].Phrase.Clear();
            if (_fault == "mismatched denominator")
                items[0].Answers.Add(new Answer("extra", items[0].Phrase) { IsCorrect = true });
            return Task.FromResult(items);
        };
        var subscriptions = DispatchProxy.Create<IRefTestSubscriptionService, ServiceProxy>();
        ((ServiceProxy)(object)subscriptions).Call = (_, _) => Task.CompletedTask;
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
    public async Task OriginalLinkAndSessionObserveTheSameReleasesAcrossSubmissionAndRefresh()
    {
        var (id, link) = await SeedAsync(completed: false);
        var choice = await PrivacyNoticeTestData.OfferedChoiceAsync(_client, link);
        var accepted = await ChangeAsync("acceptPrivacyNotice", choice);
        Assert.Equal("READY", accepted.GetProperty("availability").GetString());
        Assert.Empty(accepted.GetProperty("questions").EnumerateArray());
        var token = await ExchangeAsync(link);
        var running = await ChangeAsync("startRefTest",
            new { token, noticeReceiptId = accepted.GetProperty("noticeReceiptId").GetString() });
        Assert.Equal("RUNNING", running.GetProperty("availability").GetString());
        var order = AnswerOrder(running);
        Assert.NotEmpty(order);
        foreach (var question in running.GetProperty("questions").EnumerateArray())
        {
            Assert.Equal(JsonValueKind.Null, question.GetProperty("number").ValueKind);
            foreach (var answer in question.GetProperty("answers").EnumerateArray())
                Assert.Equal(JsonValueKind.Null, answer.GetProperty("key").ValueKind);
        }
        var progress = await ChangeAsync("saveRefTestProgress",
            new { token, currentQuestionIndex = 1, selectedAnswerIds = Selected, language = "de" });
        Assert.Equal(1, progress.GetProperty("currentQuestionIndex").GetInt32());
        Assert.Equal(Selected, progress.GetProperty("selectedAnswerIds").EnumerateArray().Select(a => a.GetString()));
        Assert.Equal(0, _reviewLoads);
        var examLoads = _loads;

        _fixture.Now = Start.AddMinutes(2);
        var completed = await ChangeAsync("completeRefTest", new { token, selectedAnswerIds = Selected, language = "de" });
        AssertHeld(completed);
        Assert.Equal(1, _grades);
        // Reconcile a lost submission response and check that accepting the notice again cannot reveal more.
        AssertHeld(await ReadAsync(token));
        AssertHeld(await ReadAsync(link));
        var replay = await ChangeAsync("acceptPrivacyNotice", choice);
        AssertHeld(replay);
        Assert.Equal(JsonValueKind.Null, replay.GetProperty("noticeReceiptId").ValueKind);
        Assert.Equal(1, _grades);
        Assert.Equal(examLoads, _loads);
        Assert.Equal(0, _reviewLoads);

        await ReleaseAsync(id, review: false);
        var renewed = await ExchangeAsync(link);
        foreach (var credential in new[] { link, token, renewed })
            AssertScoreOnly(await ReadAsync(credential));
        Assert.Equal(examLoads, _loads);

        await ReleaseAsync(id, review: true);
        var reviewed = await ReadAsync(renewed);
        AssertReview(reviewed);
        Assert.Equal(order, AnswerOrder(reviewed));
        Assert.Equal(order, AnswerOrder(await ReadAsync(token)));
        // A completed exam remains reachable through the invitation after both deadlines have passed.
        _fixture.Now = Start.AddDays(1);
        AssertDenied(await ReadAsync(renewed));
        AssertReview(await ReadAsync(link));
        AssertReview(await ReadAsync(await ExchangeAsync(link)));
        Assert.Equal(1, _grades);
    }

    [Fact]
    public async Task ConcurrentReadersUseDistinctConnectionsToTheSameDatabase()
    {
        var (id, _) = await SeedAsync();
        await using var first = _fixture.CreateDbContext();
        await using var second = _fixture.CreateDbContext();
        Assert.NotSame(first.Database.GetDbConnection(), second.Database.GetDbConnection());
        Assert.True(await first.RefTests.AnyAsync(t => t.Id == id, Cancellation));
        Assert.True(await second.RefTests.AnyAsync(t => t.Id == id, Cancellation));
    }

    [Fact]
    public async Task AliasesFragmentsAndConcurrentReadersDoNotSharePublicationState()
    {
        var held = await SeedAsync();
        var open = await SeedAsync();
        await ReleaseAsync(open.Id, review: true);
        using var result = await ExecuteGraphQlWithVariablesAsync(_client, $$"""
            query Mixed($first: String!, $second: String!) {
              visible: refTestByToken(token: $first) { ...Snapshot }
              hidden: refTestByToken(token: $second) { ...Snapshot ... on ParticipantRefTest {
                duplicate: questions { answers { truth: isCorrect } }
              } }
            }
            fragment Snapshot on ParticipantRefTest { {{Fields}} }
            """, new { first = open.Link, second = held.Link }, Cancellation);
        Assert.Empty(GraphQlErrors(result));
        var data = result.RootElement.GetProperty("data");
        AssertReview(data.GetProperty("visible"));
        AssertHeld(data.GetProperty("hidden"));
        Assert.Empty(data.GetProperty("hidden").GetProperty("duplicate").EnumerateArray());
        Assert.Equal(1, _reviewLoads);

        var parallel = await Task.WhenAll(ReadAsync(held.Link), ReadAsync(open.Link));
        AssertHeld(parallel[0]);
        AssertReview(parallel[1]);
        Assert.Equal(2, _reviewLoads);
        Assert.Equal(_reviewLoads, _loads);
    }

    [Theory]
    [InlineData("missing question")]
    [InlineData("missing answer")]
    [InlineData("missing phrase")]
    [InlineData("mismatched denominator")]
    [InlineData("offline")]
    public async Task IncompleteReviewLeavesScoreIntactAndCanBeRetried(string fault)
    {
        var (id, link) = await SeedAsync();
        await ReleaseAsync(id, review: true);
        _fault = fault;
        var unavailable = await ReadAsync(link);
        AssertGrade(unavailable);
        Assert.Equal("RELEASED", unavailable.GetProperty("reviewAvailability").GetString());
        Assert.Equal(Selected, unavailable.GetProperty("selectedAnswerIds").EnumerateArray().Select(a => a.GetString()));
        Assert.Empty(unavailable.GetProperty("questions").EnumerateArray());
        _fault = null;
        AssertReview(await ReadAsync(link));
        Assert.Equal(2, _reviewLoads);
        Assert.Equal(0, _grades);
    }


    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task PublishedResultsRequireTheCurrentCredentialAndAnActiveAttempt(bool delete)
    {
        var (id, original) = await SeedAsync(completed: false);
        await ChangeAsync("acceptPrivacyNotice", await PrivacyNoticeTestData.OfferedChoiceAsync(_client, original));
        var oldSession = await ExchangeAsync(original);
        await using var db = _fixture.CreateDbContext();
        var attempt = await db.RefTests.SingleAsync(Cancellation);
        attempt.RegenerateToken();
        var current = attempt.GetIssuedToken();
        Complete(attempt);
        await db.SaveChangesAsync(Cancellation);
        db.ChangeTracker.Clear();
        await ReleaseAsync(id, review: true);

        foreach (var invalid in new[] { original, oldSession, id.ToString() })
            AssertDenied(await ReadAsync(invalid));
        Assert.Equal(0, _loads);
        var browser = await ExchangeAsync(current);
        AssertReview(await ReadAsync(browser));

        var released = await db.RefTests.SingleAsync(Cancellation);
        if (delete)
            db.RefTests.Remove(released);
        else
            released.Anonymize(_fixture.Now.UtcDateTime);
        await db.SaveChangesAsync(Cancellation);
        AssertDenied(await ReadAsync(current));
        AssertDenied(await ReadAsync(browser));
        Assert.Equal(1, _loads);
    }

    [Fact]
    public async Task MissingPublicationDataWithholdsEvenAPersistedGrade()
    {
        var (_, link) = await SeedAsync(withPolicy: false);
        AssertHeld(await ReadAsync(link), "UNAVAILABLE");
        Assert.Equal(0, _loads);
    }

    [Fact]
    public async Task FutureReleaseEvidenceIsUnavailableUntilTheServerClockCatchesUp()
    {
        var (id, link) = await SeedAsync();
        _fixture.Now = Start.AddHours(1);
        await ReleaseAsync(id, review: true);
        _fixture.Now = Start.AddMinutes(59);
        AssertHeld(await ReadAsync(link), "UNAVAILABLE");
        Assert.Equal(0, _loads);
        _fixture.Now = Start.AddHours(1);
        AssertReview(await ReadAsync(link));
    }

    private async Task<(Guid Id, string Link)> SeedAsync(bool completed = true, bool withPolicy = true)
    {
        var title = RefTestTitle.Create($"Publication {Guid.NewGuid():N}");
        var attempt = RefTest.Create(title.Id, Participant.FirstName, Participant.LastName, Participant.Email,
            2, 30, ["q1", "q2"], false, false, now: Start,
            schedule: new RefTestSchedule(InvitationMode.Disabled, null, Start, Start.AddHours(1), "UTC"),
            scoringPolicy: new ScoringPolicy(new(80, 1, -1, 0, false, false), ScoringOrigin.Deployment, Start, 1));
        if (withPolicy)
            attempt.FreezePublication(new PublicationPolicy(new(PublicationMode.Manual, PublicationMode.Manual),
                false, PublicationOrigin.Override, Start, 1));
        if (completed)
        {
            attempt.AcceptPrivacyNotice("v1", Start);
            Complete(attempt);
        }
        await using var db = _fixture.CreateDbContext();
        if (!completed)
            await PrivacyNoticeTestData.EnsurePublishedAsync(db, Start);
        db.AddRange(title, attempt);
        await db.SaveChangesAsync(Cancellation);
        return (attempt.Id, attempt.GetIssuedToken());
    }

    private void Complete(RefTest attempt)
    {
        attempt.Start("v1", Start);
        attempt.SaveProgress(1, Selected, "de", Start);
        attempt.Complete(1, 1, 2, 50, Selected, ["q2"], [], "de", now: Start.AddMinutes(2));
        _fixture.Now = Start.AddMinutes(3);
    }

    private async Task ReleaseAsync(Guid id, bool review)
    {
        await using var db = _fixture.CreateDbContext();
        var attempt = await db.RefTests.SingleAsync(t => t.Id == id, Cancellation);
        var state = attempt.PublicationState!;
        var stamp = new PublicationStamp(_fixture.Now.UtcDateTime, PublicationTrigger.Manual, null);
        attempt.ApplyPublication(state with { Score = state.Score ?? stamp, Review = review ? stamp : null });
        if (!review)
            attempt.SendResults(_fixture.Now.UtcDateTime); // Legacy mail status must not grant an answer key.
        await db.SaveChangesAsync(Cancellation);
    }

    private static Question QuestionFor(string id)
    {
        var phrase = new Dictionary<string, string> { ["de"] = $"Frage {id}", ["en"] = $"Question {id}" };
        return new Question(id, phrase, [
            new Answer($"{id}-right", phrase) { IsCorrect = true, Number = "a" },
            new Answer($"{id}-wrong", phrase) { IsCorrect = false, Number = "b" }
        ]) { Number = id };
    }

    private async Task<JsonElement> RequestAsync(string query, object variables)
    {
        using var result = await ExecuteGraphQlWithVariablesAsync(_client, query, variables, Cancellation);
        Assert.Empty(GraphQlErrors(result));
        return result.RootElement.GetProperty("data").GetProperty("mine").Clone();
    }

    private Task<JsonElement> ReadAsync(string token) => RequestAsync($$"""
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

    private async Task<JsonElement> ChangeAsync(string operation, object input)
    {
        var inputType = char.ToUpperInvariant(operation[0]) + operation[1..] + "Input";
        var result = await RequestAsync($$"""
            mutation($input: {{inputType}}!) {
              mine: {{operation}}(input: $input) { participantRefTest { {{Fields}} } errors { __typename } }
            }
            """, new { input });
        return result.GetProperty("participantRefTest");
    }

    private static string[] AnswerOrder(JsonElement view) =>
        view.GetProperty("questions").EnumerateArray().SelectMany(q => q.GetProperty("answers").EnumerateArray())
            .Select(a => a.GetProperty("id").GetString()!).ToArray();

    private static void AssertDenied(JsonElement view) =>
        Assert.Equal("RefTestNotFoundError", view.GetProperty("__typename").GetString());

    private static void AssertHeld(JsonElement view, string state = "PENDING")
    {
        Assert.Equal("COMPLETED", view.GetProperty("availability").GetString());
        Assert.Equal(state, view.GetProperty("scoreAvailability").GetString());
        Assert.Equal(2, view.GetProperty("numberOfQuestions").GetInt32());
        Assert.Equal(0, view.GetProperty("questionTotal").GetInt32());
        foreach (var name in new[] { "points", "questionScore", "answerScore", "answerTotal", "passingPercentage", "scoringOutcome" })
            Assert.Equal(JsonValueKind.Null, view.GetProperty(name).ValueKind);
        AssertNoReview(view, state);
    }

    private static void AssertNoReview(JsonElement view, string state)
    {
        Assert.Equal(state, view.GetProperty("reviewAvailability").GetString());
        Assert.Empty(view.GetProperty("questions").EnumerateArray());
        Assert.Empty(view.GetProperty("selectedAnswerIds").EnumerateArray());
        Assert.Equal(JsonValueKind.Null, view.GetProperty("currentQuestionIndex").ValueKind);
    }

    private static void AssertGrade(JsonElement view)
    {
        Assert.Equal("COMPLETED", view.GetProperty("availability").GetString());
        Assert.Equal("RELEASED", view.GetProperty("scoreAvailability").GetString());
        Assert.Equal(2, view.GetProperty("questionTotal").GetInt32());
        Assert.Equal(1, view.GetProperty("questionScore").GetInt32());
        Assert.Equal(1, view.GetProperty("answerScore").GetInt32());
        Assert.Equal(2, view.GetProperty("answerTotal").GetInt32());
        Assert.Equal(50, view.GetProperty("points").GetDouble());
        Assert.Equal(80, view.GetProperty("passingPercentage").GetInt32());
        Assert.Equal("FAILED", view.GetProperty("scoringOutcome").GetString());
    }

    private static void AssertScoreOnly(JsonElement view)
    {
        AssertGrade(view);
        Assert.True(view.GetProperty("resultsSent").GetBoolean());
        AssertNoReview(view, "PENDING");
    }

    private static void AssertReview(JsonElement view)
    {
        AssertGrade(view);
        Assert.Equal("RELEASED", view.GetProperty("reviewAvailability").GetString());
        Assert.Equal(Selected, view.GetProperty("selectedAnswerIds").EnumerateArray().Select(a => a.GetString()));
        var questions = view.GetProperty("questions");
        Assert.Equal(2, questions.GetArrayLength());
        foreach (var question in questions.EnumerateArray())
        {
            var id = question.GetProperty("id").GetString();
            Assert.Equal(id, question.GetProperty("number").GetString());
            Assert.Equal($"Frage {id}", question.GetProperty("phrase").GetProperty("de").GetString());
            var answers = question.GetProperty("answers").EnumerateArray()
                .ToDictionary(a => a.GetProperty("id").GetString()!, a => a.GetProperty("key").GetBoolean());
            Assert.True(answers[$"{id}-right"]);
            Assert.False(answers[$"{id}-wrong"]);
        }
    }

    // Keep the database alive between requests, but never share a SqliteConnection
    // across parallel GraphQL resolvers or simultaneous participant requests.
    private sealed class ParticipantFixture : TimeProvider, IDbContextFactory<RefTestManagementContext>, IDisposable
    {
        private readonly string _connectionString =
            $"Data Source=publication-{Guid.NewGuid():N};Mode=Memory;Cache=Shared;Pooling=False";
        private readonly SqliteConnection _keeper;

        public ParticipantFixture()
        {
            _keeper = new SqliteConnection(_connectionString);
            _keeper.Open();
            using var db = CreateDbContext();
            db.Database.EnsureCreated();
        }

        public DateTimeOffset Now { get; set; }
        public override DateTimeOffset GetUtcNow() => Now;

        public RefTestManagementContext CreateDbContext() => new(
            new DbContextOptionsBuilder<RefTestManagementContext>()
                .UseSqlite(_connectionString)
                .AddInterceptors(new ConcurrencyTokenInterceptor(),
                    new AuditSaveChangesInterceptor(new HttpContextAccessor(), new AuditLogOptions()))
                .Options);

        public void Dispose() => _keeper.Dispose();
    }

    public async ValueTask DisposeAsync()
    {
        _client.Dispose();
        await _app.DisposeAsync();
        _fixture.Dispose();
    }
}
