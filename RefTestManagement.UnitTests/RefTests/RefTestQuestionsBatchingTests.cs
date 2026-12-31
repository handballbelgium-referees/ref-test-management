using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Api.Configurations;
using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using Handball.Belgium.RefTestManagement.Api.Graphql.Types;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>
/// Selecting <c>questions</c> on many RefTests in one request must not call the external question
/// bank once per RefTest, and each RefTest must still get its own questions in its own order.
/// </summary>
public sealed class RefTestQuestionsBatchingTests
{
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
            scheduledAt: Opening, now: Opening.AddDays(-10));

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
        attempt.AcceptPrivacyNotice("v1", Opening);
        attempt.Start("v1", Opening);
        if (completed)
            attempt.Complete(1, 1, 1, 100, ["a1"], [], [], now: Opening.AddMinutes(1));

        var questions = new CountingQuestionsService();
        var view = attempt.ToParticipantDto(Opening.AddMinutes(2), TimeSpan.FromDays(7));
        await using var app = await StartServerAsync(questions, view);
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

    private static string[] QuestionIds(JsonElement refTest) =>
        [.. refTest.GetProperty("questions").EnumerateArray().Select(q => q.GetProperty("id").GetString()!)];

    private static async Task<WebApplication> StartServerAsync(IIhfRulesQuestionsService questions,
        ParticipantRefTestDto? participant = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Services.AddHttpContextAccessor();
        builder.Services.AddTaskBasedAuthorization();
        builder.Services.AddSingleton(questions);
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
            QuestionIds = questionIds
        };
    }

    private sealed record Call(IReadOnlyList<string> Ids, bool IncludeNumber, bool IncludeIsCorrect);

    private sealed class CountingQuestionsService : IIhfRulesQuestionsService
    {
        public ConcurrentQueue<Call> Calls { get; } = new();

        public Task<List<Question>> GetQuestionsByIdAsync(IReadOnlyList<string> ids, bool includeNumber = false,
            bool includeIsCorrect = false, bool randomAnswerOrder = true, CancellationToken cancellationToken = default)
        {
            Calls.Enqueue(new Call([.. ids], includeNumber, includeIsCorrect));
            // Like the real question bank: unknown IDs are simply absent from the result.
            // Return all metadata even when unrequested to exercise server-side redaction.
            return Task.FromResult<List<Question>>(
                [.. ids.Where(id => id != "missing").Select(id => new Question(id, new Dictionary<string, string>(),
                    [new Answer("a1", new Dictionary<string, string>()) { Number = "A", IsCorrect = true }])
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
