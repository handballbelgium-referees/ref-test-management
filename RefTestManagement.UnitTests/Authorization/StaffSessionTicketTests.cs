using System.Globalization;
using System.Net;
using System.Security.Claims;
using Handball.Belgium.RefTestManagement.Api;
using Handball.Belgium.RefTestManagement.Api.Identity;
using Handball.Belgium.RefTestManagement.Api.Services;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Microsoft.Net.Http.Headers;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class StaffSessionTicketTests : TimeProvider, IPermissionSnapshotService
{
    private const string Scheme = CookieAuthenticationDefaults.AuthenticationScheme;
    private static CancellationToken Cancellation => TestContext.Current.CancellationToken;
    private readonly Exchange _exchange = new();
    private DateTimeOffset _now = DateTimeOffset.UtcNow;
    private string _subject = "A";
    private string _grant = Permissions.RefTests.ViewList;
    private bool _available = true;
    private int _reads;
    private int _forced;
    private CookieAuthenticationOptions _cookie = null!;
    private TestServer _server = null!;
    public override DateTimeOffset GetUtcNow() => _now;

    [Theory]
    [InlineData(IdentityProvider.Auth0)]
    [InlineData(IdentityProvider.Keycloak)]
    public async Task RenewalsDoNotReplaceTheCompanionOrResurrectAnEarlierSignIn(IdentityProvider provider)
    {
        await using var app = await StartAsync(provider);
        var first = await SignInAsync();
        var original = await RequestAsync(first);
        var marker = StaffSession.Current(original);
        Assert.NotNull(marker);
        Assert.False(marker == first.Binding || original.User.Claims.Any(c => c.Value == marker));
        Assert.False(original.Response.Headers.ContainsKey(HeaderNames.SetCookie));

        _now = _now.AddMinutes(29);
        Assert.False((await RequestAsync(first)).Response.Headers.ContainsKey(HeaderNames.SetCookie));
        _now = _now.AddMinutes(2);
        var sliding = await RequestAsync(first);
        Assert.True(marker == StaffSession.Current(sliding));
        var renewed = Renewal(sliding, first);
        _grant = Permissions.RefTests.Create;
        var changed = await RequestAsync(renewed);
        Assert.True(changed.User.HasClaim("permissions", _grant));
        Assert.True(marker == StaffSession.Current(changed));
        var delayed = Renewal(changed, renewed);
        Assert.False((await RequestAsync(delayed)).Response.Headers.ContainsKey(HeaderNames.SetCookie));

        var signedOut = await RequestAsync(renewed, "/sign-out");
        var deletions = signedOut.Response.GetTypedHeaders().SetCookie;
        Assert.Equal(2, deletions.Count);
        Assert.True(deletions.All(item => item.Expires < _now));
        await DeniedAsync(delayed with { Binding = null });
        foreach (var subject in new[] { "A", "B" })
        {
            _subject = subject;
            var fresh = await SignInAsync();
            var current = StaffSession.Current(await RequestAsync(fresh));
            Assert.True(current != null && current != marker && fresh.Binding != first.Binding);
            await DeniedAsync(delayed with { Binding = fresh.Binding });
        }
    }

    [Fact]
    public async Task ExpiredLegacyPartialAndInconsistentPairsAreRejectedBeforeAnyProviderCall()
    {
        await using var app = await StartAsync();
        var pair = await SignInAsync(expiring: true);
        await DeniedAsync(pair with { Binding = null });
        await DeniedAsync(pair with { Ticket = null });
        foreach (var claim in new[] { new Claim("sub", "B"), new Claim("sub", "A", ClaimValueTypes.String, "other"),
                     new Claim(ClaimTypes.NameIdentifier, "B") })
        {
            await DeniedAsync(Change(pair, ticket =>
            {
                var identity = (ClaimsIdentity)ticket.Principal.Identity!;
                if (claim.Type == "sub") identity.RemoveClaim(identity.FindFirst("sub"));
                identity.AddClaim(claim);
            }));
        }
        foreach (var property in new[] { ".staff.marker", ".staff.binding", ".staff.subject", ".staff.authority" })
            await DeniedAsync(Change(pair, ticket => ticket.Properties.Items[property] = "invalid"));
        await DeniedAsync(Change(pair, ticket => ticket.Properties.Items.Clear()));
        await DeniedAsync(Change(pair, ticket => ticket.Properties.UpdateTokenValue("expires_at", "invalid")));
        await DeniedAsync(Change(pair, ticket => ticket.Properties.UpdateTokenValue("refresh_token", "")));
        _now = _now.AddHours(2);
        await DeniedAsync(pair);
        Assert.Equal(0, _exchange.Calls);
        Assert.Equal(0, _reads);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, false)]
    [InlineData(HttpStatusCode.TooManyRequests, true)]
    [InlineData(HttpStatusCode.ServiceUnavailable, true)]
    public async Task RefreshFailureNeverRenewsOrDeletesAPairPastTheSlidingThreshold(HttpStatusCode status, bool temporary)
    {
        await using var app = await StartAsync();
        _exchange.Status = status;
        var pair = await SignInAsync(expiring: true);
        _now = _now.AddMinutes(31);
        await DeniedAsync(pair, temporary);
        Assert.Equal(1, _exchange.Calls);
        Assert.Equal(0, _reads);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedPermissionSyncAfterRotationCannotRecoverStaleClaims(bool sharedResultExpired)
    {
        await using var app = await StartAsync(IdentityProvider.Keycloak,
            sharedResultExpired ? TimeSpan.FromMilliseconds(1) : null);
        var pair = await SignInAsync(expiring: true);
        _now = _now.AddMinutes(31);
        _available = false;
        await DeniedAsync(pair, temporary: true);
        Assert.Equal(1, _forced);
        _available = true;
        _exchange.Status = HttpStatusCode.BadRequest;
        if (sharedResultExpired)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(30), Cancellation);
            await DeniedAsync(pair);
            Assert.Equal(2, _exchange.Calls);
            Assert.Equal(1, _forced);
            return;
        }
        var recovered = await RequestAsync(pair);
        var renewed = Renewal(recovered, pair);
        Assert.True(Read(renewed).Properties.GetTokenValue("refresh_token") == "rotated");
        Assert.True(StaffSession.Current(recovered) == Read(pair).Properties.Items[".staff.marker"]);
        Assert.Equal(1, _exchange.Calls);
        Assert.Equal(2, _forced);
    }

    private async Task<WebApplication> StartAsync(IdentityProvider provider = IdentityProvider.Auth0,
        TimeSpan? lifetime = null)
    {
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        var section = IdentityProviderSelector.SettingsPath(provider);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Identity:Provider"] = provider.ToString(),
            [$"{section}:Domain"] = "tenant.example.test",
            [$"{section}:Authority"] = "https://tenant.example.test/realms/test",
            [$"{section}:ClientId"] = "fixture",
            [$"{section}:ClientSecret"] = Guid.NewGuid().ToString(),
            [$"{section}:Audience"] = "fixture"
        }).Build();
        builder.Services.AddSingleton<IDataProtectionProvider>(new EphemeralDataProtectionProvider());
        builder.Services.AddSingleton<IPermissionSnapshotService>(this);
        builder.Services.AddSingleton(_ => new OidcTokenRefresher(NullLogger<OidcTokenRefresher>.Instance,
            TimeSpan.FromSeconds(5), lifetime));
        builder.Services.AddSecurityConfiguration(config);
        builder.Services.Configure<CookieAuthenticationOptions>(Scheme, options =>
        {
            options.TimeProvider = this;
            options.ExpireTimeSpan = TimeSpan.FromHours(1);
        });
        builder.Services.Configure<OpenIdConnectOptions>(IdentityProviderSelector.SchemeName(provider), options =>
        {
            options.Configuration = new OpenIdConnectConfiguration { TokenEndpoint = "https://tenant.example.test/token" };
            options.Backchannel = new HttpClient(_exchange);
        });
        var app = builder.Build();
        app.UseAuthentication();
        app.Run(async context =>
        {
            if (context.Request.Path == "/sign-in")
            {
                var principal = new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim("sub", _subject), new Claim("permissions", _grant)], Scheme));
                var properties = new AuthenticationProperties();
                if (context.Request.Query.ContainsKey("refresh"))
                    properties.StoreTokens([
                        new() { Name = "access_token", Value = "prior" },
                        new() { Name = "refresh_token", Value = "fixture" },
                        new() { Name = "expires_at", Value = DateTimeOffset.UnixEpoch.ToString("o", CultureInfo.InvariantCulture) }
                    ]);
                await context.SignInAsync(Scheme, principal, properties);
            }
            if (context.Request.Path == "/sign-out") await context.SignOutAsync(Scheme);
            await context.Response.StartAsync();
        });
        await app.StartAsync(Cancellation);
        _server = app.GetTestServer();
        _cookie = app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(Scheme);
        return app;
    }

    private readonly record struct Pair(string? Ticket, string? Binding)
    {
        public override string ToString() => "Synthetic cookie pair";
    }

    private Task<HttpContext> RequestAsync(Pair cookies, string path = "/", bool expiring = false) =>
        _server.SendAsync(context =>
        {
            context.Request.Scheme = "https";
            context.Request.Path = path;
            if (expiring) context.Request.QueryString = new("?refresh");
            var parts = new List<string>();
            if (cookies.Ticket != null) parts.Add($"{_cookie.Cookie.Name}={cookies.Ticket}");
            if (cookies.Binding != null) parts.Add($"{StaffSession.CookieName}={cookies.Binding}");
            if (parts.Count > 0) context.Request.Headers.Cookie = string.Join("; ", parts);
        }, Cancellation);

    private async Task<Pair> SignInAsync(bool expiring = false)
    {
        var context = await RequestAsync(default, "/sign-in", expiring);
        var cookies = context.Response.GetTypedHeaders().SetCookie;
        Assert.Equal(2, cookies.Count);
        var companion = cookies.Single(c => c.Name == StaffSession.CookieName);
        Assert.True(companion.Secure && companion.HttpOnly);
        Assert.Equal(Microsoft.Net.Http.Headers.SameSiteMode.Strict, companion.SameSite);
        Assert.True(companion.Path == "/" && !companion.Domain.HasValue);
        Assert.Null(companion.MaxAge);
        Assert.Null(companion.Expires);
        return new(cookies.Single(c => c.Name == _cookie.Cookie.Name).Value.Value, companion.Value.Value);
    }

    private Pair Renewal(HttpContext context, Pair original)
    {
        var cookies = context.Response.GetTypedHeaders().SetCookie;
        Assert.Equal(_cookie.Cookie.Name, Assert.Single(cookies.Select(cookie => cookie.Name.Value)));
        return original with { Ticket = cookies[0].Value.Value };
    }

    private AuthenticationTicket Read(Pair pair) => _cookie.TicketDataFormat.Unprotect(pair.Ticket!)!;

    private Pair Change(Pair pair, Action<AuthenticationTicket> change)
    {
        var ticket = Read(pair);
        change(ticket);
        return pair with { Ticket = _cookie.TicketDataFormat.Protect(ticket) };
    }

    private async Task DeniedAsync(Pair pair, bool temporary = false)
    {
        var request = await RequestAsync(pair);
        Assert.False(request.User.Identity?.IsAuthenticated == true);
        Assert.True(StaffSession.Current(request) is null);
        Assert.Equal(temporary, StaffSession.Unavailable(request));
        Assert.False(request.Response.Headers.ContainsKey(HeaderNames.SetCookie));
    }

    public Task<IReadOnlySet<string>?> GetCurrentPermissionsAsync(ClaimsPrincipal principal,
        CancellationToken cancellationToken = default)
    {
        _reads++;
        return Task.FromResult<IReadOnlySet<string>?>(_available ? new HashSet<string> { _grant } : null);
    }

    public Task<IReadOnlySet<string>?> RefreshForSubjectAsync(ClaimsPrincipal principal,
        CancellationToken cancellationToken = default)
    {
        _forced++;
        return GetCurrentPermissionsAsync(principal, cancellationToken);
    }

    private sealed class Exchange : HttpMessageHandler
    {
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;
        public int Calls { get; private set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            var body = Status switch
            {
                HttpStatusCode.OK => """{"access_token":"next","expires_in":300,"refresh_token":"rotated"}""",
                HttpStatusCode.BadRequest => """{"error":"invalid_grant"}""",
                _ => "{}"
            };
            return Task.FromResult(new HttpResponseMessage(Status) { Content = new StringContent(body) });
        }
    }
}
