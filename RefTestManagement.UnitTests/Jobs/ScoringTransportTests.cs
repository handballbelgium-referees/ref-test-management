using System.Diagnostics.Metrics;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Services;
using Handball.Belgium.RefTestManagement.Infrastructure.Extensions;
using Handball.Belgium.RefTestManagement.Infrastructure.IhfRules;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ScoringTransportTests
{
    private const int LostReply = 0;
    private const int NoReply = -1;

    // Use the generated GraphQL client and its real HTTP resilience pipeline. Counting
    // calls to the scoring service alone would miss retries inside that pipeline.
    [Theory]
    [InlineData(LostReply)]
    [InlineData(NoReply)]
    [InlineData(429)]
    [InlineData(503)]
    [InlineData(200)]
    public async Task OneScoringInvocationMakesAtMostOneHttpAttempt(int firstStatus)
    {
        var ct = TestContext.Current.CancellationToken;
        var sends = 0;
        var reads = 0;
        // Only count this test's async flow when the suite runs other scores in parallel.
        var counters = new AsyncLocal<List<string>?> { Value = [] };
        using var listener = new MeterListener();
        listener.InstrumentPublished = (instrument, current) =>
        {
            if (instrument.Name == "reftest.scoring.events") current.EnableMeasurementEvents(instrument);
        };
        listener.SetMeasurementEventCallback<long>((_, _, tags, _) =>
        {
            foreach (var tag in tags)
                if (tag.Key == "stage" && tag.Value is string stage) counters.Value?.Add(stage);
        });
        listener.Start();
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var bank = builder.Build();
        bank.MapPost("/graphql", async (HttpRequest request) =>
        {
            var body = await request.ReadFromJsonAsync<System.Text.Json.JsonElement>(request.HttpContext.RequestAborted);
            if (body.GetProperty("operationName").GetString() == "GetRandomQuestionIds")
            {
                if (Interlocked.Increment(ref reads) == 1) return Results.StatusCode(503);
                return Results.Json(new
                {
                    data = new { questions = new { __typename = "QuestionConnection", nodes = new[] { new { __typename = "Question", id = "q" } } } }
                });
            }
            if (Interlocked.Increment(ref sends) == 1 && firstStatus != 200)
            {
                if (firstStatus == NoReply)
                    await Task.Delay(Timeout.InfiniteTimeSpan, request.HttpContext.RequestAborted);
                if (firstStatus == LostReply)
                {
                    request.HttpContext.Abort();
                    return Results.Empty;
                }
                return Results.StatusCode(firstStatus);
            }
            return Results.Json(new
            {
                data = new
                {
                    calculateScore = new
                    {
                        __typename = "Score", score = 1, total = 1, percentage = "100.00%",
                        wrongQuestionsIds = Array.Empty<string>(), wrongAnswerIds = Array.Empty<string>()
                    }
                }
            });
        });
        await bank.StartAsync(ct);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(LanguageConfiguration.CreateDefault());
        services.AddSingleton(new ScoreConfiguration());
        services.AddIhfRulesQuestionsHttpClient(bank.Urls.Single() + "/graphql");
        services.AddScoped<IIhfRulesQuestionsService, IhfRulesQuestionsService>();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var client = scope.ServiceProvider.GetRequiredService<IIhfRulesQuestionsService>();
        var error = await Record.ExceptionAsync(() => client.CalculateScoreAsync(["q"], ["a"], ct));
        Assert.Equal(1, sends);
        if (firstStatus != 200) Assert.NotNull(error);
        else Assert.Null(error);

        // A later durable recovery is a new invocation and must still be able to score.
        var score = await client.CalculateScoreAsync(["q"], ["a"], ct);
        Assert.Equal(100, score.Percentage);
        Assert.InRange(sends, firstStatus == 200 ? 1 : 2, 2);
        if (firstStatus == 200)
        {
            Assert.Equal(["q"], await client.GetRandomQuestionIdsAsync(1, ct));
            Assert.Equal(2, reads);
        }
        Assert.Equal(2, counters.Value.Count(s => s == "invocation"));
        Assert.Equal(sends, counters.Value.Count(s => s == "http_attempt"));
        Assert.Contains(firstStatus switch
        {
            429 => "http_429",
            503 => "http_5xx",
            NoReply => "http_cancelled_or_timeout",
            LostReply => "http_transport_error",
            _ => "http_2xx"
        }, counters.Value);
    }
}
