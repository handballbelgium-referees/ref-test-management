using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Api.Configurations;
using Handball.Belgium.RefTestManagement.Api.Graphql.Queries;
using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using Handball.Belgium.RefTestManagement.Api.Graphql.Types;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Services;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.IhfRules;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using StrawberryShake;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>
/// Selecting <c>questions</c> on many RefTests in one request must not call the external question
/// bank once per RefTest, and each RefTest must still get its own questions in its own order.
/// </summary>
public sealed class RefTestQuestionsBatchingTests
{
    [Theory]
    [InlineData(true, true)]
    [InlineData(true, false)]
    [InlineData(false, false)]
    public async Task MissingCorrectnessIsSafeOnlyWhenTheFieldWasNotRequested(bool review, bool present)
    {
        var ct = TestContext.Current.CancellationToken;
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(LanguageConfiguration.CreateDefault());
        services.AddTransient<IhfRulesQuestionsService>();
        services.AddIHFRulesQuestionsClient().ConfigureHttpClient(
            (_, client) => client.BaseAddress = new Uri("https://ihf.invalid/graphql"),
            builder => builder.ConfigurePrimaryHttpMessageHandler(() => new AnswerResponse(present)));
        await using var provider = services.BuildServiceProvider();
        var adapter = provider.GetRequiredService<IhfRulesQuestionsService>();
        Task<List<Question>> Read() => adapter.GetQuestionsByIdAsync(["q"], includeIsCorrect: review,
            randomAnswerOrder: false, cancellationToken: ct);
        if (review && !present)
            await Assert.ThrowsAsync<RulesQuestionsUnavailableException>(Read);
        else
            Assert.Equal(present, Assert.Single(Assert.Single(await Read()).Answers).IsCorrect);
    }

    private sealed class AnswerResponse(bool present) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var answer = new Dictionary<string, object?>
            {
                ["__typename"] = "Answer", ["id"] = "a", ["phrase"] = "A", ["translations"] = null
            };
            if (present)
                answer["isCorrect"] = true;
            var question = new
            {
                __typename = "Question", id = "q", phrase = "Q", translations = (object?)null,
                answers = new { __typename = "AnswerConnection", nodes = new[] { answer } }
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = JsonContent.Create(new { data = new { questionsById = new[] { question } } })
            });
        }
    }

    [Fact]
    public async Task StaffReviewRestrictionRedactsEveryAnswerListButPreservesScoresAndParticipants()
    {
        var ct = TestContext.Current.CancellationToken;
        var questions = new CountingQuestionsService();
        await using var app = await StartServerAsync(questions, review: false);
        using var client = app.GetTestClient();
        using var response = await ExecuteAsync(client, """
            { refTests { answerScore selected: selectedAnswerIds wrongAnswerIds wrongQuestionIds } }
            """, ct);
        Assert.False(response.RootElement.TryGetProperty("errors", out _));
        var rows = response.RootElement.GetProperty("data").GetProperty("refTests");
        Assert.Equal(3, rows.GetArrayLength());
        foreach (var row in rows.EnumerateArray())
        {
            Assert.Equal(1, row.GetProperty("answerScore").GetInt32());
            foreach (var field in new[] { "selected", "wrongAnswerIds", "wrongQuestionIds" })
                Assert.Empty(row.GetProperty(field).EnumerateArray());
        }
        Assert.Empty(questions.Calls);
    }

    [Theory]
    [InlineData(false, FeatureAccess.Disabled)]
    [InlineData(null, FeatureAccess.Unavailable)]
    public async Task StaffBatchLoaderRefusesDirectQuestionRequestsBeforeAnyUpstreamCall(bool? review, string expected)
    {
        var ct = TestContext.Current.CancellationToken;
        var questions = new CountingQuestionsService();
        await using var app = await StartServerAsync(questions, review: review);
        await using var scope = app.Services.CreateAsyncScope();
        foreach (var keys in new QuestionKey[][] { [], [new("q1", true, true, false)] })
        {
            var failure = await Assert.ThrowsAsync<HotChocolate.GraphQLException>(() =>
                DataLoaders.GetQuestionByKey(keys, scope.ServiceProvider, ct));
            Assert.Equal(expected, Assert.Single(failure.Errors).Code);
        }
        Assert.Empty(questions.Calls);
    }

    [Theory]
    [InlineData(false, FeatureAccess.Disabled)]
    [InlineData(null, FeatureAccess.Unavailable)]
    public async Task UnavailableStaffReviewBlocksAliasesBeforeTheQuestionBank(bool? review, string expected)
    {
        var ct = TestContext.Current.CancellationToken;
        var questions = new CountingQuestionsService();
        await using var app = await StartServerAsync(questions, review: review);
        using var client = app.GetTestClient();
        using var response = await ExecuteAsync(client, """
            { refTests { preview: questions(includeIsCorrect: true) { id } alternate: questions { id } } }
            """, ct);
        var errors = response.RootElement.GetProperty("errors").EnumerateArray().ToArray();
        Assert.NotEmpty(errors);
        Assert.All(errors, error => Assert.Equal(expected, error.GetProperty("extensions").GetProperty("code").GetString()));
        Assert.Empty(questions.Calls);
    }

    [Fact]
    public async Task QuestionsForManyRefTestsLoadInOneUpstreamCall()
    {
        var ct = TestContext.Current.CancellationToken;
        var questions = new CountingQuestionsService();
        await using var app = await StartServerAsync(questions);

        using var result = await ExecuteAsync(app.GetTestClient(),
            "query { refTests { questions(includeNumber: true) { id } } }", ct);

        var refTests = result.RootElement.GetProperty("data").GetProperty("refTests");
        Assert.Equal(["q2", "q1"], QuestionIds(refTests[0]));
        Assert.Equal(["q1", "q3"], QuestionIds(refTests[1]));
        Assert.Equal(["q3"], QuestionIds(refTests[2]));

        var call = Assert.Single(questions.Calls);
        Assert.Equal(["missing", "q1", "q2", "q3"], call.Ids.Order());
        Assert.True(call.IncludeNumber);
    }

    [Fact]
    public async Task DifferentArgumentsAreLoadedSeparately()
    {
        var ct = TestContext.Current.CancellationToken;
        var questions = new CountingQuestionsService();
        await using var app = await StartServerAsync(questions);

        using var result = await ExecuteAsync(app.GetTestClient(),
            "query { refTests { a: questions(includeIsCorrect: true) { id } b: questions { id } } }", ct);

        Assert.False(result.RootElement.TryGetProperty("errors", out _));
        Assert.Equal(2, questions.Calls.Count);
        Assert.Contains(questions.Calls, call => call.IncludeIsCorrect);
        Assert.Contains(questions.Calls, call => !call.IncludeIsCorrect);
    }

    private static readonly DateTime Opening = new(2031, 2, 11, 8, 0, 0, DateTimeKind.Utc);

    private static RefTest ScheduledAttempt() =>
        RefTest.Create(Guid.NewGuid(), "Test", "User", "test@example.org", 1, 30, ["q1"], false, false,
            scheduledAt: Opening, now: Opening.AddDays(-10),
            scoringPolicy: RefTestScoringPolicy.Confirm(new(), Opening.AddDays(-10)));

    [Theory]
    [InlineData(-1, ParticipantAvailability.Waiting)]
    [InlineData(0, ParticipantAvailability.Ready)]
    [InlineData(7, ParticipantAvailability.Closed)]
    public async Task BeforeStartNestedSelectionsNeverReachQuestionBank(int day, ParticipantAvailability expected)
    {
        var ct = TestContext.Current.CancellationToken;
        var view = ScheduledAttempt().ToParticipantDto(Opening.AddDays(day), TimeSpan.FromDays(7));
        Assert.Equal(expected, view.Availability);
        Assert.Empty(view.QuestionIds);
        var questions = new CountingQuestionsService();
        await using var app = await StartServerAsync(questions, view);
        using var result = await ExecuteAsync(app.GetTestClient(), """
            query {
              participant {
                questions { id }
                ...ExamContent
              }
            }
            fragment ExamContent on ParticipantRefTest {
              nested: questions { answers { id isCorrect } }
              currentQuestionIndex selectedAnswerIds questionTotal questionScore answerScore answerTotal percentage
            }
            """, ct);

        Assert.False(result.RootElement.TryGetProperty("errors", out _));
        var participant = result.RootElement.GetProperty("data").GetProperty("participant");
        Assert.Empty(QuestionIds(participant));
        Assert.Equal(0, participant.GetProperty("nested").GetArrayLength());
        Assert.Equal(0, participant.GetProperty("selectedAnswerIds").GetArrayLength());
        Assert.Equal(0, participant.GetProperty("questionTotal").GetInt32());
        foreach (var field in new[] { "currentQuestionIndex", "questionScore", "answerScore", "answerTotal", "percentage" })
            Assert.Equal(JsonValueKind.Null, participant.GetProperty(field).ValueKind);
        Assert.Empty(questions.Calls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyCompletedParticipantQuestionsRequestNumbersAndCorrectness(bool completed)
    {
        var ct = TestContext.Current.CancellationToken;
        var attempt = ScheduledAttempt();
        attempt.FreezePublication(new PublicationPolicy(new(PublicationMode.Immediate, PublicationMode.Immediate),
            false, PublicationOrigin.Override, Opening.AddDays(-10), 1));
        attempt.AcceptPrivacyNotice("v1", Opening);
        attempt.Start("v1", Opening);
        if (completed)
        {
            attempt.Complete(1, 1, 1, 100, ["a1"], [], [], now: Opening.AddMinutes(1));
            var stamp = new PublicationStamp(Opening.AddMinutes(1), PublicationTrigger.Completion, null);
            attempt.ApplyPublication(new(attempt.CompletionId!.Value, stamp, stamp));
        }

        var questions = new CountingQuestionsService();
        var view = attempt.ToParticipantDto(Opening.AddMinutes(2), TimeSpan.FromDays(7));
        await using var app = await StartServerAsync(questions, view, review: false);
        using var result = await ExecuteAsync(app.GetTestClient(),
            "query { participant { questions { id number answers { number isCorrect } } } }", ct);

        Assert.False(result.RootElement.TryGetProperty("errors", out _));
        var question = result.RootElement.GetProperty("data").GetProperty("participant").GetProperty("questions")[0];
        Assert.Equal("q1", question.GetProperty("id").GetString());
        Assert.Equal(completed ? "1" : null, question.GetProperty("number").GetString());
        var answer = question.GetProperty("answers")[0];
        Assert.Equal(completed ? "A" : null, answer.GetProperty("number").GetString());
        Assert.Equal(completed ? JsonValueKind.True : JsonValueKind.Null, answer.GetProperty("isCorrect").ValueKind);
        var call = Assert.Single(questions.Calls);
        Assert.Equal(completed, call.IncludeNumber);
        Assert.Equal(completed, call.IncludeIsCorrect);
    }

    [Theory]
    [InlineData(ParticipantResultAvailability.Pending, ParticipantResultAvailability.Pending)]
    [InlineData(ParticipantResultAvailability.Released, ParticipantResultAvailability.Pending)]
    [InlineData(ParticipantResultAvailability.Unavailable, ParticipantResultAvailability.Unavailable)]
    [InlineData(ParticipantResultAvailability.Pending, ParticipantResultAvailability.Released)]
    public async Task CompletedSelectionsDoNotReachTheBankUnlessBothReleasesArePresent(
        ParticipantResultAvailability score, ParticipantResultAvailability review)
    {
        var ct = TestContext.Current.CancellationToken;
        var questions = new CountingQuestionsService();
        // Even a stale projection with question IDs must not trigger a fetch through an alias.
        await using var app = await StartServerAsync(questions, CompletedView(score, review));
        using var result = await ExecuteAsync(app.GetTestClient(), """
            query { participant { scoreAvailability reviewAvailability questions { id } ...Review } }
            fragment Review on ParticipantRefTest { hidden: questions { answers { id isCorrect } } }
            """, ct);
        Assert.False(result.RootElement.TryGetProperty("errors", out _));
        var row = result.RootElement.GetProperty("data").GetProperty("participant");
        Assert.Empty(QuestionIds(row));
        Assert.Equal(0, row.GetProperty("hidden").GetArrayLength());
        Assert.Equal(score.ToString().ToUpperInvariant(), row.GetProperty("scoreAvailability").GetString());
        Assert.Equal(review.ToString().ToUpperInvariant(), row.GetProperty("reviewAvailability").GetString());
        Assert.Empty(questions.Calls);
    }

    [Theory]
    [InlineData("missing-question")]
    [InlineData("duplicate-question")]
    [InlineData("unknown-question")]
    [InlineData("missing-selection")]
    [InlineData("duplicate-answer")]
    [InlineData("empty-answers")]
    [InlineData("missing-key")]
    [InlineData("partial-key")]
    [InlineData("missing-phrase")]
    [InlineData("outage")]
    public async Task IncompleteReviewPreservesScoreAndCanBeRetriedInStableOrder(string failure)
    {
        var ct = TestContext.Current.CancellationToken;
        var count = 0;
        var questions = new CountingQuestionsService
        {
            Response = () =>
            {
                var first = new Question("q1", new Dictionary<string, string> { ["fr"] = "Question" },
                    [new Answer("a1", new Dictionary<string, string> { ["fr"] = "A" }) { IsCorrect = true },
                     new Answer("a2", new Dictionary<string, string> { ["fr"] = "B" })]);
                var second = new Question("q2", new Dictionary<string, string> { ["fr"] = "Question" },
                    [new Answer("a3", new Dictionary<string, string> { ["fr"] = "C" }) { IsCorrect = true },
                     new Answer("a4", new Dictionary<string, string> { ["fr"] = "D" }) { IsCorrect = true }]);
                if (++count == 1)
                    return failure switch
                    {
                        "missing-question" => [first],
                        "duplicate-question" => [first, first],
                        "unknown-question" => [first, second with { Id = "other" }],
                        "missing-selection" => [first with { Answers = [first.Answers[0]] }, second],
                        "duplicate-answer" => [first, second with { Answers = [first.Answers[0]] }],
                        "empty-answers" => [first, second with { Answers = [] }],
                        "partial-key" => [first, second with { Answers = [second.Answers[0]] }],
                        "missing-phrase" => [first with { Phrase = new Dictionary<string, string>() }, second],
                        "missing-key" => [first, second with { Answers = [second.Answers[0] with { IsCorrect = false }] }],
                        _ => throw new RulesQuestionsUnavailableException("Test outage.", new HttpRequestException())
                    };
                if (count == 3)
                    first.Answers.Reverse();
                return [first, second];
            }
        };
        await using var app = await StartServerAsync(questions, CompletedView(
            ParticipantResultAvailability.Released, ParticipantResultAvailability.Released));
        using var client = app.GetTestClient();
        const string query = "{ participant { percentage questions { id phrase answers { id isCorrect } } } }";
        using var unavailable = await ExecuteAsync(client, query, ct);
        Assert.False(unavailable.RootElement.TryGetProperty("errors", out _));
        var row = unavailable.RootElement.GetProperty("data").GetProperty("participant");
        Assert.Equal(50d, row.GetProperty("percentage").GetDouble());
        Assert.Empty(QuestionIds(row));
        using var retry = await ExecuteAsync(client, query, ct);
        using var repeated = await ExecuteAsync(client, query, ct);
        var review = retry.RootElement.GetProperty("data").GetProperty("participant");
        Assert.Equal(["q2", "q1"], QuestionIds(review));
        var question = review.GetProperty("questions")[1];
        Assert.Equal("Question", question.GetProperty("phrase").GetProperty("fr").GetString());
        var answers = question.GetProperty("answers").EnumerateArray().ToDictionary(
            a => a.GetProperty("id").GetString()!, a => a.GetProperty("isCorrect").GetBoolean());
        Assert.True(answers["a1"]);
        Assert.False(answers["a2"]);
        Assert.True(JsonElement.DeepEquals(retry.RootElement, repeated.RootElement));
        Assert.Equal(3, questions.Calls.Count);
    }

    private static ParticipantRefTestDto CompletedView(ParticipantResultAvailability score,
        ParticipantResultAvailability review) => new()
    {
        Id = Guid.NewGuid(), Name = "Test", Email = "test@example.invalid", NumberOfQuestions = 2,
        ServerTimeUtc = Opening.AddHours(1), OpensAtUtc = Opening, StartBeforeUtc = Opening.AddDays(1),
        TimeZoneId = "UTC", Availability = ParticipantAvailability.Completed, Status = RefTestStatus.Completed,
        ScoreAvailability = score, ReviewAvailability = review, Percentage = 50, AnswerTotal = 3,
        QuestionIds = ["q2", "q1"], SelectedAnswerIds = ["a2", "a3"]
    };

    private static string[] QuestionIds(JsonElement refTest) =>
        [.. refTest.GetProperty("questions").EnumerateArray().Select(q => q.GetProperty("id").GetString()!)];

    private static async Task<WebApplication> StartServerAsync(IIhfRulesQuestionsService questions,
        ParticipantRefTestDto? participant = null, bool? review = true)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddTaskBasedAuthorization();
        builder.Services.AddSingleton(questions);
        if (review is { } enabled)
            builder.Services.AddSingleton(FeatureCreationTests.Access(SettingsBaseline.Default.Values with
                { Features = FeatureSelection.Defaults.With(SettingId.FeatureStaffQuestionReview, enabled) }));
        if (participant is not null)
            builder.Services.AddSingleton(participant);
        var graphQlLimits = new GraphQlLimitsConfiguration();
        builder.Services
            .AddGraphQLServer()
            .AddQueryType<Query>()
            .AddType<RefTestType>()
            .AddType<QuestionType>()
            .AddType<AnswerType>()
            .AddType<ParticipantRefTestType>()
            .AddType<ParticipantQuestionType>()
            .AddType<ParticipantAnswerType>()
            .AddDefaultNodeIdSerializer(useUrlSafeBase64: true)
            .AddGlobalObjectIdentification(false)
            .ModifyCostOptions(options =>
            {
                options.EnforceCostLimits = graphQlLimits.EnforceCostLimits;
                options.MaxFieldCost = graphQlLimits.MaxFieldCost;
                options.MaxTypeCost = graphQlLimits.MaxTypeCost;
                // The test query returns at most three RefTests, so estimate the fixture lists accordingly.
                options.DefaultListSize = 3;
            })
            .AddAuthorization();

        var app = builder.Build();
        app.Use(async (context, next) =>
        {
            context.User = new ClaimsPrincipal(new ClaimsIdentity(
                [new Claim("permissions", Permissions.RefTests.ViewDetailQuestions)], "test"));
            await next();
        });
        app.MapGraphQL();
        await app.StartAsync();
        return app;
    }

    private static async Task<JsonDocument> ExecuteAsync(HttpClient client, string query, CancellationToken ct)
    {
        using var content = new StringContent(JsonSerializer.Serialize(new { query }), Encoding.UTF8, "application/json");
        using var response = await client.PostAsync("/graphql", content, ct);
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadAsStringAsync(ct);
            throw new InvalidOperationException($"GraphQL request failed with {(int)response.StatusCode}: {error}");
        }

        return await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
    }

    public sealed class Query
    {
        public ParticipantRefTestDto GetParticipant([HotChocolate.Service] ParticipantRefTestDto participant) => participant;

        public RefTestDto[] RefTests =>
        [
            NewRefTest(["q2", "q1"]),
            NewRefTest(["q1", "q3"]),
            NewRefTest(["q3", "missing"])
        ];

        private static RefTestDto NewRefTest(List<string> questionIds) => new()
        {
            Id = Guid.NewGuid(),
            FirstName = "Test",
            LastName = "User",
            FullName = "Test User",
            Email = "test@example.org",
            QuestionIds = questionIds,
            AnswerScore = 1,
            SelectedAnswerIds = ["selected"],
            WrongAnswerIds = ["wrong"],
            WrongQuestionIds = ["question"]
        };
    }

    private sealed record Call(IReadOnlyList<string> Ids, bool IncludeNumber, bool IncludeIsCorrect);

    private sealed class CountingQuestionsService : IIhfRulesQuestionsService
    {
        public ConcurrentQueue<Call> Calls { get; } = new();
        public Func<List<Question>>? Response { get; init; }

        public Task<List<Question>> GetQuestionsByIdAsync(IReadOnlyList<string> ids, bool includeNumber = false,
            bool includeIsCorrect = false, bool randomAnswerOrder = true, CancellationToken cancellationToken = default)
        {
            Calls.Enqueue(new Call([.. ids], includeNumber, includeIsCorrect));
            if (Response != null)
                return Task.FromResult(Response());
            // Like the real question bank: unknown IDs are simply absent from the result.
            // Return all metadata even when unrequested to exercise server-side redaction.
            return Task.FromResult<List<Question>>(
                [.. ids.Where(id => id != "missing").Select(id => new Question(id, new Dictionary<string, string> { ["en"] = "Q" },
                    [new Answer("a1", new Dictionary<string, string> { ["en"] = "A" }) { Number = "A", IsCorrect = true }])
                    { Number = "1" })]);
        }

        public Task<List<string>> GetRandomQuestionIdsAsync(int count, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<List<string>> GetQuestionIdsByNumberAsync(List<string> numbers, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<List<Question>> SearchQuestionsByNumberAsync(string? number, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<List<Question>> GetQuestionsByNumberAsync(List<string> numbers, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();

        public Task<ScoreCalculation> CalculateScoreAsync(IReadOnlyList<string> questionIds,
            IReadOnlyList<string> selectedAnswerIds, ScoringPolicy policy, CancellationToken cancellationToken = default) =>
            throw new NotSupportedException();
    }
}
