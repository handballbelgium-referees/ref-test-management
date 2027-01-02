using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Api;
using Handball.Belgium.RefTestManagement.Api.Controllers;
using Handball.Belgium.RefTestManagement.Api.Identity;
using Handball.Belgium.RefTestManagement.Api.Services;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Privacy;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTitles;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate.Subscriptions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.IdentityModel.Tokens;
using static Handball.Belgium.RefTestManagement.Security.Permissions.RefTests;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class StaffSessionRequestTests : IPermissionSnapshotService, ILivePermissionVerifier, IAsyncDisposable
{
    private const string Header = "X-RTM-Staff-Session";
    private const string Probe = "/Account/Session";
    private const string Graph = "/graphql";
    private const string Logout = "/Account/Logout";
    private const string Issuer = "https://tenant.example.test";
    private const string Audience = "fixture";
    private const string Proxy = "http://localhost:4200";
    private string[] _grants = [ViewList, ViewDetail, UpdateDetails, SendInvitations];
    private bool _reviewRevoked;
    private static readonly object ListQuery = new { query = "{ page: refTests(first: 1) { nodes { id } } }" };
    private static CancellationToken Ct => TestContext.Current.CancellationToken;
    private readonly SymmetricSecurityKey _key = new(RandomNumberGenerator.GetBytes(32));
    private readonly SqliteTestDatabase _database = SqliteTestDatabase.Create();
    private readonly RefTestSubscriptionStreamTests.FakeSource _source = new();
    private RefTestSubscriptionStreamTests.FakeReceiver _receiver = null!;
    private WebApplication _app = null!;
    private HttpClient _client = null!;
    private RefTest _attempt = null!;
    private int _initialEvents;
    private int _permissionReads;
    private bool _outage;
    private string? _actor;

    private const string PreviewMailbox = """
        mutation Preview($input: PreviewMailboxReviewInput!) {
          previewMailboxReview(input: $input) { availableActions confirmation errorCode }
        }
        """;

    private const string ApplyMailbox = """
        mutation Apply($input: ApplyMailboxReviewInput!) {
          applyMailboxReview(input: $input) { errorCode }
        }
        """;

    [Theory]
    [InlineData(IdentityProvider.Auth0)]
    [InlineData(IdentityProvider.Keycloak)]
    public async Task MailboxReviewRequiresTheSameBoundSignInAndFreshGrant(IdentityProvider provider)
    {
        _grants = [Permissions.Privacy.ReviewMailbox];
        await StartAsync(provider);
        var editor = await SignInAsync("A");
        var email = _attempt.Email;
        const string action = "RECORD_DISPUTE";
        var preview = new { query = PreviewMailbox, variables = new { input = new { email, action } } };
        var response = await SendAsync(Graph, editor, body: preview);
        Assert.DoesNotContain(email, response.Body);
        Assert.False(response.Json.TryGetProperty("errors", out _));
        var reply = response.Json.GetProperty("data").GetProperty("previewMailboxReview");
        Assert.Null(reply.GetProperty("errorCode").GetString());
        var confirmation = reply.GetProperty("confirmation").GetString();
        Assert.False(string.IsNullOrEmpty(confirmation));
        var apply = new
        {
            query = ApplyMailbox,
            variables = new { input = new { email, action, confirmation, privatelyRecorded = true, ambiguityResolved = false } }
        };
        var fresh = await SignInAsync("A");
        await SendAsync(Graph, fresh with { Marker = editor.Marker }, HttpStatusCode.Conflict, apply);
        var mismatch = await SendAsync(Graph, fresh, body: apply);
        Assert.Equal("INVALID_PREVIEW", mismatch.Json.GetProperty("data").GetProperty("applyMailboxReview")
            .GetProperty("errorCode").GetString());
        Assert.DoesNotContain(confirmation, mismatch.Body);
        _reviewRevoked = true;
        var denied = await SendAsync(Graph, editor, body: apply);
        Assert.True(denied.Json.TryGetProperty("errors", out _));
        Assert.DoesNotContain(email, denied.Body);
        Assert.DoesNotContain(confirmation, denied.Body);
        _reviewRevoked = false;
        await using var read = _database.CreateContext();
        Assert.False(await read.MailboxReviewRequirements.AnyAsync(Ct));
        var applied = await SendAsync(Graph, editor, body: apply);
        Assert.Null(applied.Json.GetProperty("data").GetProperty("applyMailboxReview").GetProperty("errorCode").GetString());
        Assert.True(await read.MailboxReviewRequirements.AnyAsync(Ct));
    }

    [Fact]
    public async Task MailboxReviewRejectsUnboundBearerInlineInputAndMultipleLookups()
    {
        _grants = [Permissions.Privacy.ReviewMailbox];
        await StartAsync();
        var editor = await SignInAsync("A");
        var input = new { email = _attempt.Email, action = "RECORD_DISPUTE" };
        var variables = new { input };
        var preview = new { query = PreviewMailbox, variables };
        var unbound = editor with { Marker = null };
        var anonymous = await SendAsync(Graph, unbound, body: preview);
        Assert.True(anonymous.Json.TryGetProperty("errors", out _));
        var bearer = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer, Audience = Audience, Expires = DateTime.UtcNow.AddMinutes(5),
            Subject = new ClaimsIdentity([new Claim("sub", "service")]),
            SigningCredentials = new SigningCredentials(_key, SecurityAlgorithms.HmacSha256)
        });
        var service = await SendAsync(Graph, unbound, body: preview, bearer: bearer);
        Assert.Equal("FORBIDDEN", service.Json.GetProperty("data").GetProperty("previewMailboxReview")
            .GetProperty("errorCode").GetString());
        var inline = await SendAsync(Graph, editor, body: new
        {
            query = """
                mutation {
                  previewMailboxReview(input: { email: "original@example.invalid", action: RECORD_DISPUTE }) {
                    errorCode confirmation
                  }
                }
                """
        });
        Assert.DoesNotContain(input.email, inline.Body);
        Assert.Equal("INVALID_INPUT", inline.Json.GetProperty("data").GetProperty("previewMailboxReview")
            .GetProperty("errorCode").GetString());
        var aliases = await SendAsync(Graph, editor, body: new
        {
            query = """
                mutation Alias($input: PreviewMailboxReviewInput!) {
                  first: previewMailboxReview(input: $input) { errorCode confirmation }
                  second: previewMailboxReview(input: $input) { errorCode confirmation }
                }
                """, variables
        });
        var fields = aliases.Json.GetProperty("data").EnumerateObject().ToArray();
        Assert.Equal(2, fields.Length);
        Assert.All(fields, field =>
        {
            Assert.Equal("INVALID_INPUT", field.Value.GetProperty("errorCode").GetString());
            Assert.Null(field.Value.GetProperty("confirmation").GetString());
        });
        var batch = await SendAsync(Graph, editor, sse: true,
            body: new { query = PreviewMailbox, variables = new[] { variables, variables } });
        Assert.DoesNotContain(input.email, batch.Body);
        Assert.DoesNotContain("\"confirmation\":\"", batch.Body);
        Assert.Contains("INVALID_INPUT", batch.Body);

        using var requestBatch = new HttpRequestMessage(HttpMethod.Post, Graph)
        {
            Content = JsonContent.Create(new[] { preview, preview })
        };
        requestBatch.Headers.Add("Cookie", editor.Cookies);
        requestBatch.Headers.Add(Header, editor.Marker);
        requestBatch.Headers.Accept.ParseAdd("text/event-stream");
        using var result = await _client.SendAsync(requestBatch, Ct);
        var body = await result.Content.ReadAsStringAsync(Ct);
        Assert.DoesNotContain(input.email, body);
        Assert.DoesNotContain("\"confirmation\":\"", body);
        Assert.True(result.Headers.CacheControl is { Private: true, NoStore: true });
    }

    [Fact]
    public async Task PrivateAccountReadsRequireTheCurrentPairAndOneMatchingMarker()
    {
        await StartAsync();
        await SendAsync(Probe, default, HttpStatusCode.Unauthorized);
        var a = await SignInAsync("A");
        var b = await SignInAsync("B");
        foreach (var endpoint in new[] { "/Account/User", "/Account/Permissions", "/Account/Capabilities?version=4" })
        {
            await SendAsync(endpoint, a);
            await SendAsync(endpoint, b with { Marker = a.Marker }, HttpStatusCode.Conflict);
            await SendAsync(endpoint, b with { Marker = null }, HttpStatusCode.Conflict);
            await SendAsync(endpoint, b with { Cookies = null }, HttpStatusCode.Unauthorized);
        }
        var active = await SendAsync("/Account/IsAuthenticated", b with { Marker = null });
        Assert.True(active.Json.GetBoolean());
        _outage = true;
        await SendAsync(Probe, b with { Marker = null }, HttpStatusCode.ServiceUnavailable);
        await SendAsync("/Account/User", b, HttpStatusCode.ServiceUnavailable);
        await SendAsync(Graph, b, HttpStatusCode.ServiceUnavailable, ListQuery);
        _outage = false;
        Assert.True((await SendAsync(Probe, b with { Marker = null })).Json.GetProperty("marker").GetString() == b.Marker);
    }

    [Theory]
    [InlineData(IdentityProvider.Auth0)]
    [InlineData(IdentityProvider.Keycloak)]
    public async Task SharedKeysPermitRenewalAcrossHostsButDelayedTicketsCannotRestoreAnOldSession(IdentityProvider provider)
    {
        var keys = new EphemeralDataProtectionProvider();
        var clock = new TicketClock();
        await using var replica = new StaffSessionRequestTests();
        await StartAsync(provider, keys, clock);
        await replica.StartAsync(provider, keys, clock);
        var first = await SignInAsync("A");
        clock.Advance(TimeSpan.FromMinutes(35));
        var renewal = await replica.SendAsync(Probe, first with { Marker = null });
        Assert.True(renewal.Json.GetProperty("marker").GetString() == first.Marker);
        var name = Assert.Single(renewal.SetCookies.Select(cookie => cookie.Name.ToString()));
        Assert.NotEqual(StaffSession.CookieName, name);
        var ticket = $"{name}={renewal.SetCookies[0].Value}";
        Browser ApplyRenewal(Browser browser)
        {
            var companion = browser.Cookies!.Split("; ").Single(pair =>
                pair.StartsWith(StaffSession.CookieName + "=", StringComparison.Ordinal));
            return browser with { Cookies = $"{ticket}; {companion}" };
        }

        // The original ticket has expired. Only the replica's renewal can work here.
        clock.Advance(TimeSpan.FromMinutes(30));
        await SendAsync("/Account/User", first, HttpStatusCode.Unauthorized);
        var renewed = ApplyRenewal(first);
        await SendAsync("/Account/User", renewed);
        await replica.SendAsync(Logout, renewed, post: true);
        await SendAsync(Probe, new(ticket, null), HttpStatusCode.Unauthorized);

        // A delayed response writes only its ticket over the next sign-in's cookies.
        var second = await replica.SignInAsync("B");
        var mismatched = ApplyRenewal(second);
        var reads = _permissionReads;
        await SendAsync(Probe, mismatched with { Marker = null }, HttpStatusCode.Unauthorized);
        await SendAsync(Graph, mismatched with { Marker = first.Marker }, HttpStatusCode.Unauthorized, ListQuery);
        await SendAsync(Logout, mismatched, HttpStatusCode.Unauthorized, post: true);
        Assert.Equal(reads, _permissionReads);
        var fresh = await SignInAsync("B");
        await replica.SendAsync("/Account/User", fresh);
        await replica.SendAsync("/Account/User", fresh with { Marker = second.Marker }, HttpStatusCode.Conflict);
    }

    [Fact]
    public async Task AProtectedPreUpgradeTicketCannotBootstrapOrUseStaffAccess()
    {
        await StartAsync();
        var current = await SignInAsync("A");
        const string scheme = CookieAuthenticationDefaults.AuthenticationScheme;
        var options = _app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(scheme);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(
            [new Claim("sub", "A"), new Claim("permissions", ViewList)], scheme));
        var ticket = options.TicketDataFormat.Protect(new AuthenticationTicket(principal, scheme));
        var legacy = current with { Cookies = $"{options.Cookie.Name}={ticket}" };
        var reads = _permissionReads;
        await SendAsync(Probe, legacy with { Marker = null }, HttpStatusCode.Unauthorized);
        await SendAsync("/Account/User", legacy, HttpStatusCode.Unauthorized);
        await SendAsync(Graph, legacy, HttpStatusCode.Unauthorized, ListQuery);
        await SendAsync(Logout, legacy, HttpStatusCode.Unauthorized, post: true);
        Assert.Equal(reads, _permissionReads);
    }

    [Theory]
    [InlineData("A")]
    [InlineData("B")]
    public async Task ASecondSignInCannotSubmitTheFirstEditorsCorrection(string subject)
    {
        await StartAsync();
        var a = await SignInAsync("A");
        var page = await SendAsync(Graph, a, body: ListQuery);
        var id = page.Json.GetProperty("data").GetProperty("page").GetProperty("nodes")[0].GetProperty("id").GetString();
        var edit = new
        {
            query = """
                mutation PublicName($input: UpdateRefTestDetailsInput!) {
                  renamed: updateRefTestDetails(input: $input) {
                    refTest { id recipientCorrectionOutcome }
                  }
                }
                """,
            variables = new { input = new
            {
                id, firstName = "Test", lastName = "Fixture", email = "corrected@example.invalid",
                expectedVersion = _attempt.Version, confirmSameParticipant = true, resendInvitation = true
            } }
        };
        var b = await SignInAsync(subject);
        var stale = b with { Marker = a.Marker };
        await SendAsync("/GrApHqL/", stale, HttpStatusCode.Conflict, edit);
        await SendAsync(Graph, stale, HttpStatusCode.Conflict, new[] { edit, edit });
        await SendAsync(Graph, b with { Marker = "invalid" }, HttpStatusCode.Conflict, edit);
        await SendAsync(Graph, b, HttpStatusCode.Conflict, edit, duplicate: true);
        var anonymous = await SendAsync(Graph, b with { Marker = null }, body: edit, cacheCheck: false);
        Assert.True(anonymous.Json.TryGetProperty("errors", out _));
        Assert.True(_actor is null);
        await using (var read = _database.CreateContext())
        {
            Assert.Equal(_attempt.Version, (await read.RefTests.SingleAsync(Ct)).Version);
            Assert.Equal(_initialEvents, await read.AuditEvents.CountAsync(Ct));
            Assert.False(await read.Jobs.AnyAsync(Ct));
        }
        var saved = await SendAsync(Graph, b, body: edit);
        Assert.Equal("REQUESTED", saved.Json.GetProperty("data").GetProperty("renamed").GetProperty("refTest")
            .GetProperty("recipientCorrectionOutcome").GetString());
        await using var check = _database.CreateContext();
        Assert.Equal(_attempt.Version + 1, (await check.RefTests.SingleAsync(Ct)).Version);
        Assert.Equal(_initialEvents + 2, await check.AuditEvents.CountAsync(Ct));
        Assert.Equal(JobType.InvitationEmail, (await check.Jobs.SingleAsync(Ct)).JobType);
    }

    [Fact]
    public async Task UnboundParticipantTrafficNeverUsesOrRefreshesAnAmbientStaffIdentity()
    {
        await StartAsync();
        var a = await SignInAsync("A");
        var before = _permissionReads;
        _outage = true;
        foreach (var cookies in new[] { a.Cookies, null, ".AspNetCore.Cookies=invalid" })
        {
            var unbound = new Browser(cookies, null);
            var request = new
            {
                query = """
                    mutation Exchange($input: CreateRefTestSessionInput!) {
                      createRefTestSession(input: $input) { participantSessionDto { sessionToken } }
                    }
                    """,
                variables = new { input = new { token = _attempt.GetIssuedToken() } }
            };
            var reply = await SendAsync(Graph, unbound, body: request, cacheCheck: false);
            Assert.True(_actor is null);
            Assert.True(reply.Json.GetProperty("data").GetProperty("createRefTestSession")
                .GetProperty("participantSessionDto").GetProperty("sessionToken").ValueKind == JsonValueKind.String);
            Assert.True(reply.SetCookies.Length == 0);
            var mixed = await SendAsync(Graph, unbound, body: new
            {
                query = "{ public: __typename privateRows: refTests(first: 1) { nodes { id } } }"
            }, cacheCheck: false);
            Assert.True(mixed.Json.TryGetProperty("errors", out _));
            Assert.True(_actor is null);
        }
        Assert.Equal(before, _permissionReads);
    }

    [Fact]
    public async Task ExplicitBearerUsesTheValidatedBearerAndCannotFallBackToCookies()
    {
        await StartAsync();
        var a = await SignInAsync("A");
        var unbound = a with { Marker = null };
        string Issue(string audience) => new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = Issuer, Audience = audience, Expires = DateTime.UtcNow.AddMinutes(5),
            Subject = new ClaimsIdentity([new Claim("sub", "service")]),
            SigningCredentials = new SigningCredentials(_key, SecurityAlgorithms.HmacSha256)
        });
        var valid = Issue(Audience);
        var read = await SendAsync(Graph, unbound, body: ListQuery, bearer: valid);
        Assert.True(_actor == "service");
        Assert.Equal(1, read.Json.GetProperty("data").GetProperty("page").GetProperty("nodes").GetArrayLength());
        await SendAsync(Graph, unbound, HttpStatusCode.Unauthorized, ListQuery, bearer: Issue("other"));
        await SendAsync(Graph, a, HttpStatusCode.Conflict, ListQuery, bearer: valid);
    }

    [Fact]
    public async Task StaffStreamAdmissionAndReconnectBothRequireTheOpeningSession()
    {
        await StartAsync();
        var a = await SignInAsync("A");
        var b = await SignInAsync("B");
        var stream = new { query = "subscription Watch { updates: refTestsUpdated { __typename } }" };
        _source.Pipe.Writer.TryWrite(RefTestSubscriptionMessage.Create(new RefTestRescheduledEvent(_attempt.Id)));
        _source.Pipe.Writer.TryComplete();
        var result = await SendAsync(Graph, a, body: stream, sse: true);
        Assert.True(result.Body.Contains("RefTestRescheduled", StringComparison.Ordinal));
        Assert.Equal(1, _receiver.Subscriptions);
        await SendAsync(Graph, b with { Marker = a.Marker }, HttpStatusCode.Conflict, stream, sse: true);
        await SendAsync(Graph, b with { Marker = null }, body: stream, sse: true, cacheCheck: false);
        Assert.Equal(1, _receiver.Subscriptions);
    }

    [Theory]
    [InlineData(IdentityProvider.Auth0)]
    [InlineData(IdentityProvider.Keycloak)]
    public async Task OnlyTheBoundLocalPostCanLogOutDuringAnOutage(IdentityProvider provider)
    {
        await StartAsync(provider);
        var a = await SignInAsync("A");
        var b = await SignInAsync("B");
        await SendAsync(Logout, b, HttpStatusCode.MethodNotAllowed, cacheCheck: false);
        _outage = true;
        var before = _permissionReads;
        await SendAsync(Logout, b with { Marker = null }, HttpStatusCode.Conflict, post: true);
        await SendAsync(Logout, b with { Marker = a.Marker }, HttpStatusCode.Conflict, post: true);
        await SendAsync(Logout, b, HttpStatusCode.Forbidden, post: true, origin: Proxy, site: "cross-site");
        var logout = await SendAsync(Logout + "?returnUrl=https://other.example.test", b, post: true,
            origin: _client.BaseAddress!.GetLeftPart(UriPartial.Authority), site: "same-origin");
        Assert.Equal(before, _permissionReads);
        Assert.Equal(2, logout.SetCookies.Length);
        Assert.True(logout.SetCookies.All(cookie => cookie.Value.Length == 0 && cookie.Expires < DateTimeOffset.UtcNow));
        var destination = new Uri(logout.Json.GetProperty("destination").GetString()!);
        var keycloak = provider == IdentityProvider.Keycloak;
        Assert.True(destination.GetLeftPart(UriPartial.Path) == Issuer + (keycloak
            ? "/realms/test/protocol/openid-connect/logout" : "/v2/logout"));
        var query = QueryHelpers.ParseQuery(destination.Query);
        Assert.Equal(2, query.Count);
        Assert.True(query["client_id"] == "fixture");
        Assert.True(query[keycloak ? "post_logout_redirect_uri" : "returnTo"] == _client.BaseAddress!.AbsoluteUri);
    }

    [Theory]
    [InlineData(IdentityProvider.Auth0)]
    [InlineData(IdentityProvider.Keycloak)]
    public async Task TheDevelopmentProxyRequiresAnExplicitSameOriginSignal(IdentityProvider provider)
    {
        await StartAsync(provider);
        var a = await SignInAsync("A");
        var reads = _permissionReads;
        foreach (var endpoint in new[] { Probe, "/Account/User", "/Account/Permissions", "/Account/Capabilities?version=4", Logout })
        {
            var browser = endpoint == Probe ? a with { Marker = null } : a;
            await SendAsync(endpoint, browser, HttpStatusCode.Forbidden, post: endpoint == Logout, origin: Proxy);
            await SendAsync(endpoint, browser, HttpStatusCode.Forbidden, post: endpoint == Logout, origin: Proxy, site: "same-site");
            await SendAsync(endpoint, browser, HttpStatusCode.Forbidden, post: endpoint == Logout,
                origin: "https://other.example.test", site: "same-origin");
        }
        await SendAsync(Graph, a, HttpStatusCode.Forbidden, ListQuery, origin: Proxy, site: "cross-site");
        Assert.Equal(reads, _permissionReads);
        var probe = await SendAsync(Probe, a with { Marker = null }, origin: Proxy, site: "same-origin");
        Assert.True(probe.Json.GetProperty("marker").GetString() == a.Marker);
        await SendAsync("/Account/User", a, origin: Proxy, site: "same-origin");
        await SendAsync(Graph, a, body: ListQuery, origin: Proxy, site: "same-origin");
        var logout = await SendAsync(Logout, a, post: true, origin: Proxy, site: "same-origin");
        var destination = new Uri(logout.Json.GetProperty("destination").GetString()!);
        var redirect = provider == IdentityProvider.Keycloak ? "post_logout_redirect_uri" : "returnTo";
        Assert.True(QueryHelpers.ParseQuery(destination.Query)[redirect] == Proxy + "/");
    }

    private sealed class TicketClock : TimeProvider
    {
        private DateTimeOffset _now = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => _now;
        internal void Advance(TimeSpan by) => _now += by;
    }

    private async Task StartAsync(IdentityProvider provider = IdentityProvider.Auth0,
        IDataProtectionProvider? keys = null, TimeProvider? clock = null)
    {
        var factory = new SettingsTestFactory(() => _database.CreateContext(new AuditSaveChangesInterceptor(
            new HttpContextAccessor(), new AuditLogOptions().ExcludeEntity<Job>().ExcludeEntity<MailDispatchReceipt>())));
        await using (var seed = factory.CreateDbContext())
        {
            var title = RefTestTitle.Create("Test");
            _attempt = RefTest.Create(title.Id, "Test", "Fixture", "original@example.invalid", 1, 30, ["q1"], true, false);
            _attempt.SendInvitation(DateTime.UtcNow);
            seed.AddRange(title, _attempt);
            await seed.SaveChangesAsync(Ct);
            await PrivacyNoticeTestData.ConfirmAsync(seed, _attempt, DateTime.UtcNow);
            _initialEvents = await seed.AuditEvents.CountAsync(Ct);
        }

        var builder = WebApplication.CreateBuilder(new WebApplicationOptions { EnvironmentName = Environments.Development });
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var services = builder.Services;
        var section = IdentityProviderSelector.SettingsPath(provider);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Identity:Provider"] = provider.ToString(),
            [$"{section}:Domain"] = "tenant.example.test",
            [$"{section}:Authority"] = Issuer + "/realms/test",
            [$"{section}:Audience"] = Audience,
            [$"{section}:ClientId"] = "fixture",
            [$"{section}:ClientSecret"] = Guid.NewGuid().ToString()
        });
        keys ??= new EphemeralDataProtectionProvider();
        services.AddSingleton<IDataProtectionProvider>(keys);
        services.AddSecurityConfiguration(builder.Configuration);
        services.AddStaffSessionBinding();
        if (clock != null)
            services.Configure<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme, options =>
            {
                options.TimeProvider = clock;
                options.ExpireTimeSpan = TimeSpan.FromHours(1);
            });
        services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
        {
            options.Configuration = new OpenIdConnectConfiguration { Issuer = Issuer };
            options.Configuration.SigningKeys.Add(_key);
            options.TokenValidationParameters.IssuerSigningKey = _key;
            options.TokenValidationParameters.ValidIssuer = Issuer;
            options.TokenValidationParameters.ValidAudience = Audience;
        });
        services.AddTaskBasedAuthorization();
        services.AddHttpContextAccessor();
        services.AddControllers().AddApplicationPart(typeof(AccountController).Assembly);
        services.AddCors(options => options.AddDefaultPolicy(policy =>
            policy.WithOrigins(Proxy).AllowAnyMethod().AllowAnyHeader().AllowCredentials()));
        services.AddSingleton<IPermissionSnapshotService>(this);
        services.AddSingleton<ILivePermissionVerifier>(this);
        services.AddSingleton<IDbContextFactory<RefTestManagementContext>>(factory);
        services.AddScoped<IMailboxReviewStore, EfMailboxReviewStore>();
        services.AddScoped<MailboxReviewHandler>();
        services.AddSingleton(FeatureCreationTests.Access());
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IRefTestSessionTokenService>(new RefTestSessionTokenService(keys, TimeProvider.System));
        services.AddSingleton<IRecipientCorrectionUnitOfWork>(new EfRecipientCorrectionUnitOfWork(
            factory, new RefTestInvitationTokenProtection(keys), keys, TimeProvider.System, new(), new()));
        AuthorizationSchemaTests.AddApiGraphQl(services);
        _receiver = new RefTestSubscriptionStreamTests.FakeReceiver(_source);
        services.AddSingleton<ITopicEventReceiver>(_receiver);

        _app = builder.Build();
        _app.UseRouting();
        _app.UseWhen(context => !StaffSessionBinding.IsAccount(context), branch => branch.UseCors());
        _app.UseStaffSessionBinding();
        _app.UseAuthorization();
        _app.Use(async (context, next) =>
        {
            _actor = context.User.FindFirstValue("sub") ?? context.User.FindFirstValue(ClaimTypes.NameIdentifier);
            await next();
        });
        _app.MapControllers();
        _app.MapGraphQL().WithMetadata(StaffSessionBinding.GraphQL);
        _app.MapPost("/fixture/{subject}", async (HttpContext context, string subject) =>
        {
            var identity = new ClaimsIdentity([new Claim("sub", subject),
                .. _grants.Select(grant => new Claim("permissions", grant))], CookieAuthenticationDefaults.AuthenticationScheme);
            await context.SignInAsync(CookieAuthenticationDefaults.AuthenticationScheme, new ClaimsPrincipal(identity));
        });
        await _app.StartAsync(Ct);
        _client = _app.GetTestClient();
        _client.BaseAddress = new Uri("https://localhost:7039/");
        _client.Timeout = TimeSpan.FromSeconds(15);
    }

    private readonly record struct Browser(string? Cookies, string? Marker)
    {
        public override string ToString() => "Synthetic browser";
    }

    private sealed record Reply(string Body, Microsoft.Net.Http.Headers.SetCookieHeaderValue[] SetCookies)
    {
        internal JsonElement Json => JsonSerializer.Deserialize<JsonElement>(Body);
        public override string ToString() => "Synthetic response";
    }

    private async Task<Browser> SignInAsync(string subject)
    {
        var issued = await SendAsync("/fixture/" + subject, default, post: true, cacheCheck: false);
        Assert.Equal(2, issued.SetCookies.Length);
        var cookies = string.Join("; ", issued.SetCookies.Select(cookie => $"{cookie.Name}={cookie.Value}"));
        var response = await SendAsync(Probe, new(cookies, null));
        var info = response.Json;
        Assert.Equal(new[] { "version", "marker" }, info.EnumerateObject().Select(field => field.Name));
        Assert.Equal(1, info.GetProperty("version").GetInt32());
        var marker = info.GetProperty("marker").GetString();
        Assert.True(StaffSession.Valid(marker));
        return new(cookies, marker);
    }

    private async Task<Reply> SendAsync(string path, Browser browser, HttpStatusCode status = HttpStatusCode.OK,
        object? body = null, bool post = false, bool duplicate = false, string? bearer = null,
        string? origin = null, string? site = null, bool sse = false, bool cacheCheck = true)
    {
        using var request = new HttpRequestMessage(post || body != null ? HttpMethod.Post : HttpMethod.Get, path);
        if (body != null) request.Content = JsonContent.Create(body);
        request.Headers.Accept.ParseAdd(sse ? "text/event-stream" : "application/json");
        if (browser.Cookies != null) request.Headers.Add("Cookie", browser.Cookies);
        if (browser.Marker != null) request.Headers.Add(Header, browser.Marker);
        if (duplicate) request.Headers.Add(Header, browser.Marker);
        if (bearer != null) request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        if (origin != null) request.Headers.Add("Origin", origin);
        if (site != null) request.Headers.Add("Sec-Fetch-Site", site);
        using var response = await _client.SendAsync(request, Ct);
        Assert.Equal(status, response.StatusCode);
        if (cacheCheck)
            Assert.True(response.Headers.CacheControl is { Private: true, NoStore: true });
        if (path.StartsWith("/Account/", StringComparison.Ordinal))
        {
            Assert.False(response.Headers.Contains("Access-Control-Allow-Origin"));
            Assert.False(response.Headers.Contains("Access-Control-Allow-Credentials"));
        }
        var content = await response.Content.ReadAsStringAsync(Ct);
        if (!response.IsSuccessStatusCode)
        {
            Assert.False(response.Headers.Contains("Set-Cookie"));
            Assert.True(string.IsNullOrEmpty(content));
        }
        var cookies = response.Headers.TryGetValues("Set-Cookie", out var headers)
            ? headers.Select(header => Microsoft.Net.Http.Headers.SetCookieHeaderValue.Parse(header)).ToArray() : [];
        return new(content, cookies);
    }

    public Task<bool> HasPermissionAsync(ClaimsPrincipal user, string requiredPermission,
        CancellationToken cancellationToken = default) =>
        Task.FromResult(!_outage && !(_reviewRevoked && requiredPermission == Permissions.Privacy.ReviewMailbox)
            && user.HasClaim("permissions", requiredPermission));

    public Task<IReadOnlySet<string>?> GetCurrentPermissionsAsync(ClaimsPrincipal principal,
        CancellationToken cancellationToken = default)
    {
        _permissionReads++;
        return Task.FromResult<IReadOnlySet<string>?>(_outage ? null : _grants.ToHashSet());
    }

    public Task<IReadOnlySet<string>?> RefreshForSubjectAsync(ClaimsPrincipal principal,
        CancellationToken cancellationToken = default) => GetCurrentPermissionsAsync(principal, cancellationToken);

    public async ValueTask DisposeAsync()
    {
        _client?.Dispose();
        if (_app != null) await _app.DisposeAsync();
        _database.Dispose();
    }
}
