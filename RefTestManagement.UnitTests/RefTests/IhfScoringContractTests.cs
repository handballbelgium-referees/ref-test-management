using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Services;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.IhfRules;
using Microsoft.Extensions.DependencyInjection;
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
        using var services = Client(handler);
        var adapter = services.GetRequiredService<IhfRulesQuestionsService>();
        var policy = new ScoringPolicy(new(80, 1, -1, 0, false, false),
            ScoringOrigin.Deployment, DateTime.UnixEpoch, 1);
        var error = await Assert.ThrowsAsync<ScoringUnavailableException>(() =>
            adapter.CalculateScoreAsync(["q"], ["a"], policy, TestContext.Current.CancellationToken));
        Assert.Equal("REFTEST_SCORING_UNAVAILABLE", error.Message);
        Assert.Null(error.InnerException);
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
            ? new { data, errors = new[] { new { message = "Synthetic upstream detail" } } }
            : new { data };
    }

    private static ServiceProvider Client(Capture handler)
    {
        var services = new ServiceCollection();
        services.AddLogging();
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

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            Variables = body.GetProperty("variables");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(response) };
        }
    }
}
