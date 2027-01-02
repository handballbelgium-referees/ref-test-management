using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Services;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.IhfRules;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using StrawberryShake;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>Exercise the generated IHF operation and its actual wire format against an in-memory handler.</summary>
public sealed class IhfScoringContractTests
{
    [Theory]
    [InlineData(-1, 0, false, false, "a", 1, "50,00 %")]
    [InlineData(-1, -1, false, false, "a", 0, null)]
    [InlineData(-1, 0, false, false, "c", 0, "0%")]
    [InlineData(-1, 0, true, false, "c", -1, "unavailable")]
    [InlineData(0, -1, true, true, "a,b,c", 0, "100%")]
    public async Task SendsAllFrozenInputsAndUsesOfficialPointsAndClassifications(
        int wrong, int missed, bool negatives, bool penalizeAll, string selections, int points, string? display)
    {
        var handler = new Capture(Response(points, 2, display));
        using var services = Client(handler);
        var adapter = services.GetRequiredService<IhfRulesQuestionsService>();
        var policy = new ScoringPolicy(new(70, 1, wrong, missed, negatives, penalizeAll),
            ScoringOrigin.Override, DateTime.UnixEpoch, 1);
        var selected = selections.Split(',');
        var result = await adapter.CalculateScoreAsync(["q"], selected, policy, TestContext.Current.CancellationToken);

        var variables = handler.Variables;
        Assert.Equal("q", variables.GetProperty("questionIds")[0].GetString());
        Assert.Equal(selected, variables.GetProperty("selectedAnswerIds").EnumerateArray().Select(id => id.GetString()));
        var rules = variables.GetProperty("scoreConfigurationInput");
        Assert.Equal(5, rules.EnumerateObject().Count());
        Assert.Equal(1, rules.GetProperty("correct").GetInt32());
        Assert.Equal(wrong, rules.GetProperty("inCorrect").GetInt32());
        Assert.Equal(missed, rules.GetProperty("notAnswered").GetInt32());
        Assert.Equal(negatives, rules.GetProperty("negativeScore").GetBoolean());
        Assert.Equal(penalizeAll, rules.GetProperty("penalizeGuessingStrategy").GetBoolean());
        Assert.Equal(points, result.AnswerScore);
        Assert.Equal(2, result.AnswerTotal);
        Assert.Equal(points * 50d, result.Percentage);
        Assert.Equal(0, result.QuestionScore);
        Assert.Equal(1, result.QuestionTotal);
        Assert.Equal(["q"], result.WrongQuestionIds);
        Assert.Equal(["b"], result.WrongAnswerIds);
    }

    [Theory]
    [InlineData(null, 2, false)]
    [InlineData(1, null, false)]
    [InlineData(1, 0, false)]
    [InlineData(1, -1, false)]
    [InlineData(-1, 2, false)]
    [InlineData(3, 2, false)]
    [InlineData(1, 2, true)]
    public async Task InvalidOrPartialResponsesAreSafeFailures(int? points, int? total, bool withErrors)
    {
        var handler = new Capture(Response(points, total, "0%", withErrors));
        using var capture = new DiagnosticCapture();
        using var services = Client(handler, capture);
        var adapter = services.GetRequiredService<IhfRulesQuestionsService>();
        var policy = new ScoringPolicy(new(80, 1, -1, 0, false, false),
            ScoringOrigin.Deployment, DateTime.UnixEpoch, 1);
        var error = await Assert.ThrowsAsync<ScoringUnavailableException>(() =>
            adapter.CalculateScoreAsync(["q"], ["a"], policy, TestContext.Current.CancellationToken));
        Assert.Equal("REFTEST_SCORING_UNAVAILABLE", error.Message);
        Assert.Null(error.InnerException);
        Assert.Equal(1, handler.Calls);
        AssertFailure(capture, "SCORING_UNAVAILABLE", "Scoring");
    }

    [Theory]
    [InlineData("random")]
    [InlineData("numbers")]
    [InlineData("lookup")]
    [InlineData("search")]
    [InlineData("byId")]
    public async Task QuestionErrorsDiscardProviderContentAndUseOnlyLocalFailures(string operation)
    {
        var handler = new Capture(new { errors = new[] { new { message = DiagnosticCapture.Mailbox } } });
        using var capture = new DiagnosticCapture();
        using var services = Client(handler, capture);
        var adapter = services.GetRequiredService<IhfRulesQuestionsService>();
        var token = TestContext.Current.CancellationToken;
        var failure = await Record.ExceptionAsync(() => operation switch
        {
            "random" => (Task)adapter.GetRandomQuestionIdsAsync(1, token),
            "numbers" => adapter.GetQuestionIdsByNumberAsync([DiagnosticCapture.Marker], token),
            "lookup" => adapter.GetQuestionsByNumberAsync([DiagnosticCapture.Marker], token),
            "search" => adapter.SearchQuestionsByNumberAsync(DiagnosticCapture.Marker, token),
            "byId" => adapter.GetQuestionsByIdAsync([DiagnosticCapture.Marker], cancellationToken: token),
            _ => throw new InvalidOperationException()
        });

        if (operation == "byId")
        {
            Assert.True(failure is RulesQuestionsUnavailableException);
            Assert.True(failure.Message == "Failed to load questions from the IHF Rules service.");
            failure = failure.InnerException;
        }
        Assert.True(failure?.GetType() == typeof(InvalidOperationException));
        Assert.True(failure.Message == "The question lookup response was incomplete or invalid.");
        Assert.Null(failure.InnerException);
        Assert.Equal(1, handler.Calls);
        AssertFailure(capture, "QUESTIONS_UNAVAILABLE", "Questions");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task EmptyOrUnreadableScoringResponseRemainsUnavailable(bool empty)
    {
        var handler = new Capture(empty ? "" : "{" + DiagnosticCapture.Marker);
        using var capture = new DiagnosticCapture();
        using var services = Client(handler, capture);
        var adapter = services.GetRequiredService<IhfRulesQuestionsService>();
        var policy = new ScoringPolicy(new(80, 1, -1, 0, false, false),
            ScoringOrigin.Deployment, DateTime.UnixEpoch, 1);
        var error = await Assert.ThrowsAsync<ScoringUnavailableException>(() =>
            adapter.CalculateScoreAsync([DiagnosticCapture.Marker], ["a"], policy, TestContext.Current.CancellationToken));
        Assert.Null(error.InnerException);
        Assert.Equal(1, handler.Calls);
        AssertFailure(capture, "SCORING_UNAVAILABLE", "Scoring");
    }

    [Theory]
    [InlineData("random")]
    [InlineData("byId")]
    [InlineData("score")]
    public async Task UpstreamTimeoutWithoutCallerCancellationBecomesALocalFailure(string operation)
    {
        var handler = new Capture(new TaskCanceledException(DiagnosticCapture.Marker, new TimeoutException(DiagnosticCapture.Mailbox)));
        using var capture = new DiagnosticCapture();
        using var services = Client(handler, capture);
        var adapter = services.GetRequiredService<IhfRulesQuestionsService>();
        var policy = new ScoringPolicy(new(80, 1, -1, 0, false, false), ScoringOrigin.Deployment, DateTime.UnixEpoch, 1);
        var token = TestContext.Current.CancellationToken;
        var failure = await Record.ExceptionAsync(() => operation switch
        {
            "random" => (Task)adapter.GetRandomQuestionIdsAsync(1, token),
            "byId" => adapter.GetQuestionsByIdAsync(["q"], cancellationToken: token),
            "score" => adapter.CalculateScoreAsync(["q"], ["a"], policy, token),
            _ => throw new InvalidOperationException()
        });

        Assert.False(token.IsCancellationRequested);
        Assert.Equal(1, handler.Calls);
        if (operation == "byId")
        {
            Assert.True(failure is RulesQuestionsUnavailableException);
            failure = failure.InnerException;
        }
        var scoring = operation == "score";
        Assert.True(failure?.GetType() == (scoring ? typeof(ScoringUnavailableException) : typeof(InvalidOperationException)));
        Assert.False(DiagnosticCapture.ContainsMarker(failure.Message));
        Assert.Null(failure.InnerException);
        AssertFailure(capture, scoring ? "SCORING_UNAVAILABLE" : "QUESTIONS_UNAVAILABLE", scoring ? "Scoring" : "Questions");
    }

    private static void AssertFailure(DiagnosticCapture capture, string code, string operation)
    {
        Assert.False(capture.Leaked);
        var entry = Assert.Single(capture.Entries);
        Assert.Null(entry.Exception);
        Assert.Equal(93807, entry.Id.Id);
        Assert.Equal(LogLevel.Warning, entry.Level);
        Assert.Equal(code, entry.Fields["Code"]);
        Assert.Equal(operation, entry.Fields["Operation"]);
        Assert.Equal("Unavailable", entry.Fields["Outcome"]);
    }

    private static object Response(int? score, int? total, string? percentage, bool withErrors = false)
    {
        var data = new
        {
            calculateScore = new
            {
                __typename = "Score", score, total, percentage,
                wrongQuestionsIds = new[] { "q" }, wrongAnswerIds = new[] { "b" }
            }
        };
        return withErrors
            ? new { data, errors = new[] { new { message = DiagnosticCapture.Mailbox } } }
            : new { data };
    }

    private static ServiceProvider Client(Capture handler, DiagnosticCapture? capture = null)
    {
        var services = new ServiceCollection();
        services.AddLogging(logging =>
        {
            // These tests inspect the adapter directly. Host tests separately cover all HTTP providers.
            if (capture is not null)
                logging.AddProvider(capture).AddFilter((category, _) => category == typeof(IhfRulesQuestionsService).FullName);
        });
        services.AddSingleton(LanguageConfiguration.CreateDefault());
        services.AddTransient<IhfRulesQuestionsService>();
        services.AddIHFRulesQuestionsClient().ConfigureHttpClient(
            (_, client) => client.BaseAddress = new Uri("https://ihf.invalid/graphql"),
            builder => builder.ConfigurePrimaryHttpMessageHandler(() => handler));
        return services.BuildServiceProvider();
    }

    private sealed class Capture(object response) : HttpMessageHandler
    {
        public JsonElement Variables { get; private set; }
        public int Calls { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            if (response is Exception failure)
                throw failure;
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            Variables = body.GetProperty("variables");
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = response is string raw
                    ? new StringContent(raw, System.Text.Encoding.UTF8, "application/json")
                    : JsonContent.Create(response)
            };
        }
    }
}
