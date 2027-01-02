using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Security.Claims;
using Handball.Belgium.RefTestManagement.Api.Identity;
using Handball.Belgium.RefTestManagement.Auth0;
using Handball.Belgium.RefTestManagement.Auth0.Services;
using Handball.Belgium.RefTestManagement.Hosting;
using Handball.Belgium.RefTestManagement.Hosting.Services;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate.Subscriptions;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Http;
using Microsoft.Extensions.Logging;
using StackExchange.Redis;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class IdentityDiagnosticTests
{
    [Theory]
    [InlineData(true, "IDENTITY_TOKEN_FAILED", 1)]
    [InlineData(false, "IDENTITY_PERMISSIONS_FAILED", 2)]
    public async Task LiveCheckFailsClosedWithOnlyTheFailedAuth0StageAndStatus(
        bool rejectToken, string stage, int requests)
    {
        using var capture = new DiagnosticCapture();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Identity:Auth0:Domain"] = DiagnosticCapture.Domain,
            ["Identity:Auth0:Audience"] = DiagnosticCapture.Marker,
            ["Identity:Auth0:ManagementClientId"] = DiagnosticCapture.Marker,
            ["Identity:Auth0:ManagementClientSecret"] = DiagnosticCapture.Marker
        }).Build();
        var handler = new StubHandler(request =>
            !rejectToken && request.Method == HttpMethod.Post
                ? new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = JsonContent.Create(new { access_token = DiagnosticCapture.Marker, expires_in = 300 })
                }
                : new HttpResponseMessage(HttpStatusCode.Forbidden)
                {
                    ReasonPhrase = DiagnosticCapture.Marker,
                    Content = new StringContent(DiagnosticCapture.Mailbox)
                });
        var services = new ServiceCollection();
        services.AddLogging(builder => Configure(builder, capture));
        services.AddMemoryCache();
        services.AddSingleton<IConfiguration>(config);
        services.AddAuth0ManagementServices(config);
        services.Configure<HttpClientFactoryOptions>(nameof(IAuth0ManagementService),
            options => options.HttpMessageHandlerBuilderActions.Add(builder => builder.PrimaryHandler = handler));
        services.AddTransient<IIdentityPermissionSync>(sp => sp.GetRequiredService<IAuth0ManagementService>());
        services.AddTransient<LivePermissionVerifier>();
        using var provider = services.BuildServiceProvider();
        var user = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", DiagnosticCapture.Marker)], "test"));

        Assert.False(await provider.GetRequiredService<LivePermissionVerifier>()
            .HasPermissionAsync(user, DiagnosticCapture.Marker, TestContext.Current.CancellationToken));

        Assert.Equal(requests, handler.Calls);
        Assert.False(capture.Leaked);
        Assert.True(capture.Output.Contains($"event={stage} status=403 source=Auth0ManagementService", StringComparison.Ordinal));
        Assert.True(capture.Output.Contains("event=PERMISSION_CHECK_FAILED source=LivePermissionVerifier", StringComparison.Ordinal));
        Assert.False(capture.Output.Contains("HttpRequestException", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("invalid_grant", "invalid_grant", false)]
    [InlineData("temporarily_unavailable", "temporarily_unavailable", true)]
    [InlineData(DiagnosticCapture.Marker, "unknown", false)]
    public async Task RefreshRejectionUsesOnlyReviewedProtocolCodes(string received, string expected, bool transient)
    {
        using var capture = new DiagnosticCapture();
        using var factory = LoggerFactory.Create(builder => Configure(builder, capture));
        using var refresher = new OidcTokenRefresher(factory.CreateLogger<OidcTokenRefresher>());
        using var client = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.BadRequest)
        {
            Content = JsonContent.Create(new { error = received, error_description = DiagnosticCapture.Mailbox })
        }));
        var result = await refresher.RefreshAsync(Options(client), IdentityProvider.Keycloak,
            DiagnosticCapture.Marker, TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.Equal(transient, result.Transient);
        Assert.True(result.FailureReason == expected);
        Assert.False(capture.Leaked);
        Assert.True(capture.Output.Contains($"event=IDENTITY_REJECTED status=400 code={expected}", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TransportFailureDoesNotExposeRuntimeTypeInRefreshOrDiagnostics()
    {
        using var capture = new DiagnosticCapture();
        using var factory = LoggerFactory.Create(builder => Configure(builder, capture));
        using var refresher = new OidcTokenRefresher(factory.CreateLogger<OidcTokenRefresher>());
        using var client = new HttpClient(new StubHandler(_ => throw new Rtm938SentinelFailure()));
        using var request = DiagnosticReference.Begin();
        var result = await refresher.RefreshAsync(Options(client), IdentityProvider.Auth0,
            DiagnosticCapture.Marker, TestContext.Current.CancellationToken);

        Assert.False(result.Succeeded);
        Assert.True(result.Transient);
        Assert.False(DiagnosticCapture.ContainsMarker(result.ToString()));
        Assert.False(capture.Leaked);
        Assert.True(capture.Output.Contains("code=IDENTITY_UNAVAILABLE operation=TokenRefresh", StringComparison.Ordinal));
        Assert.True(capture.Output.Contains("ref=" + DiagnosticReference.Current.Value, StringComparison.Ordinal));
    }

    [Fact]
    public async Task ReleaseFailureLeavesLeaseExpiryInControl()
    {
        using var capture = new DiagnosticCapture();
        using var factory = LoggerFactory.Create(builder => Configure(builder, capture));
        var redis = DispatchProxy.Create<IConnectionMultiplexer, UnavailableRedis>();
        var sessions = new RedisRefTestSessionService(redis, Host.CreateEmptyApplicationBuilder(null).Environment,
            factory.CreateLogger<RedisRefTestSessionService>());

        await sessions.ReleaseSessionAsync(DiagnosticCapture.Marker, DiagnosticCapture.Marker);

        Assert.False(capture.Leaked);
        Assert.True(capture.Output.Contains("code=SESSION_UNAVAILABLE operation=Redis", StringComparison.Ordinal));
    }

    [Fact]
    public async Task MissedHintDoesNotReplayACommittedChangeOrExposeTheEvent()
    {
        using var capture = new DiagnosticCapture();
        using var factory = LoggerFactory.Create(builder => Configure(builder, capture));
        var sender = new FailingSender();
        var subscriptions = new RefTestSubscriptionService(sender, factory.CreateLogger<RefTestSubscriptionService>());
        var ct = TestContext.Current.CancellationToken;
        var id = Guid.NewGuid();

        await subscriptions.PublishTimeExtendedAsync(id, 90, 10, DateTime.UtcNow, ct);
        Assert.Equal(1, sender.Calls);
        // Schedule updates already have a separate, fixed refresh warning.
        var failure = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            subscriptions.PublishExamSessionRescheduledAsync(id, ct));
        Assert.True(failure.Message == "The schedule refresh could not be published.");
        Assert.Equal(2, sender.Calls);
        Assert.False(capture.Leaked);
        Assert.Equal(2, capture.Output.Split('\n').Count(line =>
            line.Contains("code=SUBSCRIPTION_FAILED operation=Subscription", StringComparison.Ordinal)));
        Assert.False(capture.Output.Contains(id.ToString(), StringComparison.Ordinal));
        Assert.False(capture.Output.Contains(nameof(RefTestTimeExtendedEvent), StringComparison.Ordinal));
        Assert.False(capture.Output.Contains(nameof(ExamSessionRescheduledEvent), StringComparison.Ordinal));
    }

    private static void Configure(ILoggingBuilder logging, DiagnosticCapture capture)
    {
        OperationalLogging.Configure(logging, HostRole.Api, capture.Stdout, capture.Stderr);
        logging.SetMinimumLevel(LogLevel.Trace);
    }

    private static OpenIdConnectOptions Options(HttpClient client) => new()
    {
        Authority = "https://" + DiagnosticCapture.Domain,
        ClientId = DiagnosticCapture.Marker,
        ClientSecret = DiagnosticCapture.Marker,
        Backchannel = client
    };

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> respond) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(respond(request));
        }
    }

    private sealed class Rtm938SentinelFailure() : Exception(DiagnosticCapture.Marker);

    public class UnavailableRedis : DispatchProxy
    {
        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            nameof(IConnectionMultiplexer.GetDatabase) => Create<IDatabase, UnavailableRedis>(),
            nameof(IDatabase.ScriptEvaluateAsync) => throw new TimeoutException(DiagnosticCapture.Marker),
            _ => throw new NotSupportedException()
        };
    }

    private sealed class FailingSender : ITopicEventSender
    {
        public int Calls { get; private set; }

        public ValueTask SendAsync<TMessage>(string topicName, TMessage message, CancellationToken cancellationToken = default)
        {
            Calls++;
            throw new Rtm938SentinelFailure();
        }

        public ValueTask CompleteAsync(string topicName) => ValueTask.CompletedTask;
    }
}
