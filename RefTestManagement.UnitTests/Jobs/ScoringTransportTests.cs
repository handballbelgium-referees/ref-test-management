using System.Diagnostics.Metrics;
using System.Net;
using System.Net.Sockets;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Services;
using Handball.Belgium.RefTestManagement.Infrastructure.Extensions;
using Handball.Belgium.RefTestManagement.Infrastructure.IhfRules;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Hosting.BackgroundServices;
using Handball.Belgium.RefTestManagement.Infrastructure.Jobs;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Http.Resilience;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class ScoringTransportTests
{
    private const int LostReply = 0;
    private const int NoReply = -1;
    private const int CallerCancelled = -2;

    [Theory]
    [InlineData(301)]
    [InlineData(302)]
    [InlineData(303)]
    [InlineData(307)]
    [InlineData(308)]
    public async Task ScoringNeverFollowsRedirects(int status)
    {
        var ct = TestContext.Current.CancellationToken;
        static WebApplication Listener()
        {
            var builder = WebApplication.CreateBuilder();
            builder.WebHost.UseUrls("http://127.0.0.1:0");
            builder.Logging.ClearProviders();
            return builder.Build();
        }

        foreach (var sameOrigin in new[] { true, false })
        {
            await using var target = Listener();
            await using var bank = Listener();
            var sourceHits = 0;
            var targetHits = 0;
            var stages = new AsyncLocal<List<string>?> { Value = [] };
            using var meter = new MeterListener();
            meter.InstrumentPublished = (instrument, listener) =>
            {
                if (instrument.Name == "reftest.scoring.events") listener.EnableMeasurementEvents(instrument);
            };
            meter.SetMeasurementEventCallback<long>((_, _, tags, _) =>
            {
                foreach (var tag in tags)
                    if (tag.Key == "stage" && tag.Value is string value) stages.Value?.Add(value);
            });
            meter.Start();
            IResult Destination()
            {
                Interlocked.Increment(ref targetHits);
                return Results.NoContent();
            }
            bank.MapMethods("/destination", ["GET", "POST"], Destination);
            target.MapMethods("/destination", ["GET", "POST"], Destination);
            await target.StartAsync(ct);
            bank.MapPost("/graphql", (HttpResponse response) =>
            {
                Interlocked.Increment(ref sourceHits);
                response.Headers.Location = (sameOrigin ? "" : target.Urls.Single()) + "/destination";
                return Results.StatusCode(status);
            });
            await bank.StartAsync(ct);
            var services = new ServiceCollection();
            var logs = CaptureBankLogs(services);
            services.AddSingleton(LanguageConfiguration.CreateDefault());
            services.AddSingleton(new ScoreConfiguration());
            services.AddIhfRulesQuestionsHttpClient(bank.Urls.Single() + "/graphql?marker=private-fixture");
            services.AddScoped<IIhfRulesQuestionsService, IhfRulesQuestionsService>();
            await using var provider = services.BuildServiceProvider();
            await using var scope = provider.CreateAsyncScope();
            var client = scope.ServiceProvider.GetRequiredService<IIhfRulesQuestionsService>();
            var error = await Record.ExceptionAsync(() => client.CalculateScoreAsync(["q"], ["private-fixture-answer"], ct));
            Assert.Equal(1, sourceHits);
            Assert.Equal(0, targetHits);
            Assert.IsType<ScoringRedirectException>(error);
            Assert.DoesNotContain("destination", error.Message);
            Assert.DoesNotContain("127.0.0.1", error.Message);
            Assert.Equal(1, stages.Value.Count(value => value == "http_attempt"));
            Assert.Contains("http_3xx", stages.Value);
            await Record.ExceptionAsync(() => client.GetRandomQuestionIdsAsync(1, ct));
            Assert.Equal(2, sourceHits);
            Assert.Equal(0, targetHits);
            await logs.VerifyAsync(provider, bank.Urls.Single(), ct);
        }
    }

    [Theory]
    [InlineData("http://bank.invalid/graphql")]
    [InlineData("https://bank.invalid/graphql#fragment")]
    [InlineData("relative")]
    public async Task InvalidEndpointIsRejectedOnlyWhenTheBankClientIsUsed(string url)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(LanguageConfiguration.CreateDefault());
        services.AddSingleton(new ScoreConfiguration());
        services.AddIhfRulesQuestionsHttpClient(url);
        services.AddScoped<IIhfRulesQuestionsService, IhfRulesQuestionsService>();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var error = await Record.ExceptionAsync(() =>
            scope.ServiceProvider.GetRequiredService<IIhfRulesQuestionsService>()
                .CalculateScoreAsync(["q"], ["a"], TestContext.Current.CancellationToken));
        Assert.NotNull(error);
        Assert.Contains("direct HTTPS", error.Message);
        Assert.DoesNotContain(url, error.Message);
    }

    // Use the generated GraphQL client and its real HTTP resilience pipeline. Counting
    // calls to the scoring service alone would miss retries inside that pipeline.
    [Theory]
    [InlineData(LostReply)]
    [InlineData(NoReply)]
    [InlineData(CallerCancelled)]
    [InlineData(429)]
    [InlineData(503)]
    [InlineData(200)]
    public async Task OneScoringInvocationMakesAtMostOneHttpAttempt(int firstStatus)
    {
        var ct = TestContext.Current.CancellationToken;
        using var firstCall = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var sends = 0;
        var reads = 0;
        // Only count this test's async flow when the suite runs other scores in parallel.
        var counters = new AsyncLocal<List<string>?> { Value = [] };
        using var listener = Listen(counters);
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
                if (firstStatus == CallerCancelled) firstCall.Cancel();
                if (firstStatus is NoReply or CallerCancelled)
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
        var logs = CaptureBankLogs(services);
        services.AddSingleton(LanguageConfiguration.CreateDefault());
        services.AddSingleton(new ScoreConfiguration());
        services.AddIhfRulesQuestionsHttpClient(bank.Urls.Single() + "/graphql?marker=private-fixture");
        services.AddScoped<IIhfRulesQuestionsService, IhfRulesQuestionsService>();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var client = scope.ServiceProvider.GetRequiredService<IIhfRulesQuestionsService>();
        // Interleave a transient question read with the scoring request on the same client.
        var read = firstStatus == 200 ? client.GetRandomQuestionIdsAsync(1, ct) : null;
        var error = await Record.ExceptionAsync(() =>
            client.CalculateScoreAsync(["q"], ["private-fixture-answer"], firstCall.Token));
        Assert.Equal(1, sends);
        if (firstStatus != 200) Assert.NotNull(error);
        else Assert.Null(error);

        // A later durable recovery is a new invocation and must still be able to score.
        var score = await client.CalculateScoreAsync(["q"], ["private-fixture-answer"], ct);
        Assert.Equal(100, score.Percentage);
        Assert.InRange(sends, firstStatus == 200 ? 1 : 2, 2);
        if (read is not null)
        {
            Assert.Equal(["q"], await read);
            Assert.Equal(2, reads);
        }
        Assert.Equal(2, counters.Value.Count(s => s == "invocation"));
        Assert.Equal(sends, counters.Value.Count(s => s == "http_attempt"));
        Assert.Contains(firstStatus switch
        {
            429 => "http_429",
            503 => "http_5xx",
            NoReply or CallerCancelled => "http_cancelled_or_timeout",
            LostReply => "http_transport_error",
            _ => "http_2xx"
        }, counters.Value);
        await logs.VerifyAsync(provider, bank.Urls.Single(), ct);
    }

    private static MeterListener Listen(AsyncLocal<List<string>?> counters)
    {
        var listener = new MeterListener();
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
        return listener;
    }

    private sealed class Attempts : DelegatingHandler
    {
        public int Reads;
        public int Scores;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (ScoringAttemptHandler.IsScoring) Interlocked.Increment(ref Scores);
            else Interlocked.Increment(ref Reads);
            return base.SendAsync(request, ct);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConnectionRefusalOmitsEndpointFromResilienceAndCallerDiagnostics(bool shortDeadline)
    {
        var ct = TestContext.Current.CancellationToken;
        // Reserve an unserved local port for the whole test, including read retries.
        using var reserved = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        reserved.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var services = new ServiceCollection();
        var logs = CaptureBankLogs(services);
        services.AddSingleton(LanguageConfiguration.CreateDefault());
        services.AddSingleton(new ScoreConfiguration());
        services.AddIhfRulesQuestionsHttpClient($"http://{reserved.LocalEndPoint}/graphql?marker=private-fixture");
        var attempts = new Attempts();
        services.Configure<HttpClientFactoryOptions>("IHFRulesQuestionsClient", options =>
            options.HttpMessageHandlerBuilderActions.Add(builder => builder.AdditionalHandlers.Add(attempts)));
        // Keep the registered policy, shortening the delays for deterministic controls.
        services.PostConfigureAll<HttpStandardResilienceOptions>(options =>
        {
            options.Retry.UseJitter = false;
            options.Retry.Delay = TimeSpan.FromMilliseconds(shortDeadline ? 3000 : 50);
            options.CircuitBreaker.MinimumThroughput = 5;
            if (shortDeadline)
            {
                options.AttemptTimeout.Timeout = TimeSpan.FromSeconds(1);
                options.TotalRequestTimeout.Timeout = TimeSpan.FromSeconds(2);
            }
        });
        services.AddScoped<IIhfRulesQuestionsService, IhfRulesQuestionsService>();
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();
        var client = scope.ServiceProvider.GetRequiredService<IIhfRulesQuestionsService>();
        var counters = new AsyncLocal<List<string>?> { Value = [] };
        using var listener = Listen(counters);
        var score = Record.ExceptionAsync(() => client.CalculateScoreAsync(["q"], ["a"], ct));
        var read = Record.ExceptionAsync(() => client.GetRandomQuestionIdsAsync(1, ct));
        var failures = await Task.WhenAll(score.AsTask(), read.AsTask());

        Assert.Equal(1, attempts.Scores);
        Assert.Equal(shortDeadline ? 1 : 4, attempts.Reads);
        Assert.Equal(1, counters.Value.Count(s => s == "invocation"));
        Assert.Equal(1, counters.Value.Count(s => s == "http_attempt"));
        Assert.Equal(1, counters.Value.Count(s => s == "http_transport_error"));
        if (shortDeadline)
        {
            Assert.True(failures[1] is Polly.Timeout.TimeoutRejectedException);
        }
        else
        {
            var blocked = await Record.ExceptionAsync(() => client.CalculateScoreAsync(["q"], ["a"], ct));
            Assert.True(blocked is Polly.CircuitBreaker.BrokenCircuitException);
            Assert.Equal(1, attempts.Scores);
        }

        // A separate healthy client proves the capture was active.
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        await using var control = builder.Build();
        await control.StartAsync(ct);
        await logs.VerifyAsync(provider, control.Urls.Single(), ct);
        foreach (var failure in failures)
        {
            if (failure is Polly.Timeout.TimeoutRejectedException && shortDeadline)
            {
                Assert.False(BankLogs.HasMarker(failure.ToString()));
                continue;
            }
            Assert.True(failure is HttpRequestException { InnerException: null,
                HttpRequestError: HttpRequestError.ConnectionError });
            Assert.False(BankLogs.HasMarker(failure.ToString()));
            await VerifyStoredFailureAsync(failure, ct);
        }
    }

    private sealed class FailedAttempt(Exception failure) : IJobHandler
    {
        public Task HandleAsync(Job job, CancellationToken cancellationToken) => Task.FromException(failure);
    }

    private static async Task VerifyStoredFailureAsync(Exception failure, CancellationToken ct)
    {
        using var db = SqliteTestDatabase.Create();
        await using var context = db.CreateContext();
        var job = Job.CreateExpiration(Guid.NewGuid(), 1, 0, "{}");
        job.MarkAsProcessing(TimeSpan.FromMinutes(1));
        context.Jobs.Add(job);
        await context.SaveChangesAsync(ct);
        await using var services = new ServiceCollection()
            .AddKeyedSingleton<IJobHandler>(JobType.RefTestExpiration, new FailedAttempt(failure))
            .BuildServiceProvider();
        var queue = new EfJobQueueStore(context, NullLogger<EfJobQueueStore>.Instance);
        await BackgroundJobService.ProcessJobAsync(job, services, queue, NullLogger.Instance, 3, ct);
        await using var check = db.CreateContext();
        var saved = await check.Jobs.FindAsync([job.Id], ct);
        Assert.NotNull(saved);
        Assert.Equal(1, saved.Attempts);
        Assert.False(string.IsNullOrEmpty(saved.ErrorMessage) || BankLogs.HasMarker(saved.ErrorMessage));
    }

    private static BankLogs CaptureBankLogs(IServiceCollection services)
    {
        var logs = new BankLogs();
        services.AddLogging(logging => logging.SetMinimumLevel(LogLevel.Debug).AddProvider(logs));
        services.Configure<HttpClientFactoryOptions>("IHFRulesQuestionsClient", options =>
            options.HttpClientActions.Add(client => client.DefaultRequestHeaders.Add("X-Test", "private-fixture-header")));
        services.AddHttpClient("control");
        return logs;
    }

    // Retain only flags, never the address, headers, payload or exception text.
    private sealed class BankLogs : ILoggerProvider
    {
        private volatile bool _exposed;
        private volatile bool _control;

        public ILogger CreateLogger(string categoryName) =>
            new Sink(this, categoryName.StartsWith("System.Net.Http.HttpClient.control.", StringComparison.Ordinal));

        public static bool HasMarker(string text) =>
            text.Contains("127.0.0.1") || text.Contains("/graphql") || text.Contains("/destination")
            || text.Contains("private-fixture");

        public void Dispose() { }

        public async Task VerifyAsync(IServiceProvider provider, string origin, CancellationToken ct)
        {
            using var control = provider.GetRequiredService<IHttpClientFactory>().CreateClient("control");
            using var response = await control.GetAsync(origin + "/control", ct);
            Assert.True(_control, "The unrelated client must still emit its HTTP events.");
            Assert.False(_exposed, "Question-bank diagnostics included a private request marker.");
        }

        private sealed class Sink(BankLogs probe, bool control) : ILogger
        {
            public bool IsEnabled(LogLevel logLevel) => true;

            public IDisposable? BeginScope<TState>(TState state) where TState : notnull
            {
                Inspect(state);
                return null;
            }

            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state,
                Exception? exception, Func<TState, Exception?, string> formatter)
            {
                if (control) probe._control = true;
                Inspect(state);
                Inspect(formatter(state, exception));
                Inspect(exception);
            }

            private void Inspect(object? value)
            {
                if (control || value is null) return;
                if (value is IEnumerable<KeyValuePair<string, object?>> fields)
                    foreach (var field in fields) Inspect(field.Value);
                if (HasMarker(value.ToString() ?? string.Empty)) probe._exposed = true;
            }
        }
    }
}
