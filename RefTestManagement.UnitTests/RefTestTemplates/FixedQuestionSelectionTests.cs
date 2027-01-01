using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Services;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.IhfRules;
using Microsoft.Extensions.DependencyInjection;
using StrawberryShake;

namespace Handball.Belgium.RefTestManagement.UnitTests;

/// <summary>Exercise the generated IHF reader and the real adapter without contacting the federation.</summary>
public sealed class FixedQuestionSelectionTests
{
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;
    private static readonly string[] Numbers = ["001", "1.2", "1:a", "1", "9"];

    [Fact]
    public async Task ReorderedResultsUseOfficialNumbersAndOneBatchPerCheck()
    {
        var items = Numbers.Reverse().Select(n => new { __typename = "Question", id = "id-" + n, number = n });
        var handler = new Lookup(JsonSerializer.Serialize(new { data = new { questionsByNumber = items } }));
        using var services = Client(handler);
        var adapter = services.GetRequiredService<IhfRulesQuestionsService>();
        var draft = new QuestionSelectionSpec(ExamQuestionSelection.Fixed, Numbers.Length, Numbers);
        Assert.Empty(await FixedQuestionSelection.MissingPositionsAsync(adapter, draft, Cancellation));
        Assert.Equal(1, handler.Calls);

        var final = await FixedQuestionSelection.ResolveAsync(adapter, Numbers.Length,
            Numbers.Select(n => " " + n + " ").ToArray(), false, Cancellation);
        Assert.NotNull(final);
        Assert.Equal(Numbers, final.Numbers);
        Assert.Equal(Numbers.Select(n => "id-" + n), final.Ids);
        Assert.Equal(2, handler.Calls);
        Assert.Equal(Numbers, handler.Requested);
    }

    [Fact]
    public async Task NullAndOmittedMatchesRemainDistinctEditablePositionsAndBlockConfirmation()
    {
        var handler = new Lookup("""
            {"data":{"questionsByNumber":[null,{"__typename":"Question","number":"1","id":"a"},
                {"__typename":"Question","number":"1.2","id":"b"},null]}}
            """);
        using var services = Client(handler);
        var adapter = services.GetRequiredService<IhfRulesQuestionsService>();
        var spec = new QuestionSelectionSpec(ExamQuestionSelection.Fixed, Numbers.Length, Numbers);
        Assert.Equal([0, 2, 4], await FixedQuestionSelection.MissingPositionsAsync(adapter, spec, Cancellation));
        var error = await Assert.ThrowsAsync<FixedQuestionSelectionException>(() =>
            FixedQuestionSelection.ResolveAsync(adapter, Numbers.Length, Numbers, false, Cancellation));
        Assert.Equal("REFTEST_QUESTIONS_MISSING", error.Code);
        Assert.Equal(2, handler.Calls);
    }

    [Theory]
    [InlineData("""{"data":null}""")]
    [InlineData("""{"data":{"questionsByNumber":null}}""")]
    [InlineData("""{"data":{"questionsByNumber":[]},"errors":[{"message":"diagnostic"}]}""")]
    [InlineData("""{"data":{"questionsByNumber":[{"__typename":"Question","number":"001","id":null}]}}""")]
    [InlineData("""{"data":{"questionsByNumber":[{"__typename":"Question","number":"","id":"a"}]}}""")]
    [InlineData("""{"data":{"questionsByNumber":[{"__typename":"Question","number":"unknown","id":"a"}]}}""")]
    [InlineData("""{"data":{"questionsByNumber":[{"__typename":"Question","number":"001","id":"a,b"}]}}""")]
    [InlineData("""{"data":{"questionsByNumber":[{"__typename":"Question","number":"001","id":"a"},{"__typename":"Question","number":"001","id":"b"}]}}""")]
    [InlineData("""{"data":{"questionsByNumber":[{"__typename":"Question","number":"001","id":"a"},{"__typename":"Question","number":"1","id":"a"}]}}""")]
    [InlineData(null)]
    public async Task InvalidResponsesFailClosedAndNeverBecomeMissingNumbers(string? body)
    {
        using var services = Client(new Lookup(body));
        var adapter = services.GetRequiredService<IhfRulesQuestionsService>();
        var spec = new QuestionSelectionSpec(ExamQuestionSelection.Fixed, Numbers.Length, Numbers);
        var preview = await Assert.ThrowsAsync<FixedQuestionSelectionException>(() =>
            FixedQuestionSelection.MissingPositionsAsync(adapter, spec, Cancellation));
        var final = await Assert.ThrowsAsync<FixedQuestionSelectionException>(() =>
            FixedQuestionSelection.ResolveAsync(adapter, Numbers.Length, Numbers, false, Cancellation));
        Assert.All(new[] { preview, final }, ex =>
        {
            Assert.Equal("REFTEST_QUESTIONS_UNAVAILABLE", ex.Code);
            Assert.Equal(ex.Code, ex.Message);
            Assert.Null(ex.InnerException);
        });
    }

    [Fact]
    public async Task RandomDraftsInvalidInputAndCallerCancellationNeverCallTheProvider()
    {
        var handler = new Lookup(null);
        using var services = Client(handler);
        var adapter = services.GetRequiredService<IhfRulesQuestionsService>();
        foreach (var mode in new[] { ExamQuestionSelection.RandomPerParticipant, ExamQuestionSelection.SharedRandom })
        {
            Assert.Empty(await FixedQuestionSelection.MissingPositionsAsync(adapter, new(mode, 2), Cancellation));
            Assert.Null(await FixedQuestionSelection.ResolveAsync(adapter, 2, null,
                mode == ExamQuestionSelection.RandomPerParticipant, Cancellation));
        }
        foreach (var values in new string[][] { ["1", " 1 "], ["1"], ["1", "a,b"], ["1", null!] })
        {
            var refusal = await Assert.ThrowsAsync<FixedQuestionSelectionException>(() =>
                FixedQuestionSelection.ResolveAsync(adapter, 2, values, false, Cancellation));
            Assert.Equal("REFTEST_QUESTIONS_INVALID", refusal.Code);
        }
        using var source = new CancellationTokenSource();
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            FixedQuestionSelection.ResolveAsync(adapter, Numbers.Length, Numbers, false, source.Token));
        Assert.Equal(0, handler.Calls);
    }

    private static ServiceProvider Client(Lookup handler)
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

    private sealed class Lookup(string? body) : HttpMessageHandler
    {
        internal int Calls { get; private set; }
        internal string?[] Requested { get; private set; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls++;
            if (body is null) throw new HttpRequestException("diagnostic");
            var document = await request.Content!.ReadFromJsonAsync<JsonElement>(token);
            Requested = document.GetProperty("variables").GetProperty("numbers")
                .EnumerateArray().Select(i => i.GetString()).ToArray();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(body, Encoding.UTF8, "application/json")
            };
        }
    }
}
