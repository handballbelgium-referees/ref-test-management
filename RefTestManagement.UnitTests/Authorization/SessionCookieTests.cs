using System.Net;
using System.Security.Claims;
using Handball.Belgium.RefTestManagement.Api;
using Handball.Belgium.RefTestManagement.Api.Controllers;
using Handball.Belgium.RefTestManagement.Api.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.OpenIdConnect;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class SessionCookieTests
{
    [Theory]
    [InlineData("Keycloak")]
    [InlineData("Auth0")]
    public async Task SessionUsesStatusCodesWhileInteractiveLoginStillRedirects(string provider)
    {
        var ct = TestContext.Current.CancellationToken;
        var builder = WebApplication.CreateBuilder();
        builder.WebHost.UseUrls("http://127.0.0.1:0");
        builder.Logging.ClearProviders();
        builder.Services.AddDataProtection().UseEphemeralDataProtectionProvider();
        builder.Configuration["Identity:Provider"] = provider;
        var settings = builder.Configuration.GetSection($"Identity:{provider}");
        settings["Authority"] = "https://fixture.invalid/realms/test";
        settings["Domain"] = "fixture.invalid";
        settings["ClientId"] = settings["ClientSecret"] = settings["Audience"] = "fixture";
        builder.Services.AddSecurityConfiguration(builder.Configuration);
        // Keep discovery and the interactive challenge entirely inside the fixture.
        builder.Services.Configure<OpenIdConnectOptions>(provider, options =>
            options.Configuration = new OpenIdConnectConfiguration
            {
                AuthorizationEndpoint = "https://fixture.invalid/authorize"
            });
        builder.Services.AddScoped<IPermissionSnapshotService, Snapshot>();
        builder.Services.AddControllersWithViews().AddApplicationPart(typeof(AccountController).Assembly);
        await using var app = builder.Build();
        app.UseRouting();
        app.UseAuthentication();
        app.UseAuthorization();
        app.Use(async (context, next) =>
        {
            // Exercise the real cookie handler's forbid path on a matched session route.
            if (context.Request.Query.ContainsKey("forbid")) await context.ForbidAsync();
            else await next();
        });
        app.MapControllers();
        await app.StartAsync(ct);
        using var client = new HttpClient(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false })
        {
            BaseAddress = new Uri(app.Urls.Single())
        };
        client.DefaultRequestHeaders.Add("Accept", "application/json, text/plain, */*");
        const string scheme = CookieAuthenticationDefaults.AuthenticationScheme;
        var options = app.Services.GetRequiredService<IOptionsMonitor<CookieAuthenticationOptions>>().Get(scheme);
        string Cookie(string? subject, bool expired = false)
        {
            var identity = new ClaimsIdentity(scheme);
            if (subject is not null) identity.AddClaim(new Claim("sub", subject));
            var properties = new AuthenticationProperties { ExpiresUtc = DateTimeOffset.UtcNow.AddHours(expired ? -1 : 1) };
            var ticket = new AuthenticationTicket(new ClaimsPrincipal(identity), properties, scheme);
            return options.Cookie.Name + "=" + options.TicketDataFormat.Protect(ticket);
        }

        async Task Check(string path, HttpStatusCode expected, string? cookie = null, bool xhr = false)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, path);
            if (cookie is not null) request.Headers.Add("Cookie", cookie);
            if (xhr) request.Headers.Add("X-Requested-With", "XMLHttpRequest");
            using var response = await client.SendAsync(request, ct);
            Assert.Equal(expected, response.StatusCode);
            Assert.Null(response.Headers.Location);
            Assert.True(response.Headers.CacheControl?.NoStore);
            var body = await response.Content.ReadAsStringAsync(ct);
            if (expected != HttpStatusCode.OK) Assert.Empty(body);
            else Assert.Contains("\"permissions\":[]", body);
        }

        foreach (var xhr in new[] { false, true })
        {
            foreach (var cookie in new[] { null, options.Cookie.Name + "=invalid", Cookie("expired", true) })
                await Check("/Account/Session", HttpStatusCode.Unauthorized, cookie, xhr);
            await Check("/account/session/?forbid", HttpStatusCode.Forbidden, Cookie("ok"), xhr);
        }
        await Check("/Account/Session", HttpStatusCode.OK, Cookie("ok"));
        await Check("/Account/Session", HttpStatusCode.Unauthorized, Cookie(null));
        await Check("/Account/Session", HttpStatusCode.Unauthorized, Cookie("rejected"));
        await Check("/Account/Session", HttpStatusCode.ServiceUnavailable, Cookie("outage"));

        using var challenge = await client.GetAsync("/Account/User", ct);
        Assert.Equal(HttpStatusCode.Redirect, challenge.StatusCode);
        Assert.Equal("/Account/Login", challenge.Headers.Location?.AbsolutePath);
        using var interactive = await client.GetAsync("/Account/Login", ct);
        Assert.Equal(HttpStatusCode.Redirect, interactive.StatusCode);
        Assert.Equal("fixture.invalid", interactive.Headers.Location?.Host);
    }

    private sealed class Snapshot : IPermissionSnapshotService
    {
        private int _calls;
        public Task<IReadOnlySet<string>?> GetCurrentPermissionsAsync(
            ClaimsPrincipal principal, CancellationToken cancellationToken = default)
        {
            var subject = principal.FindFirst("sub")?.Value;
            var unavailable = subject == "rejected" || (subject == "outage" && ++_calls > 1);
            return Task.FromResult<IReadOnlySet<string>?>(unavailable ? null : new HashSet<string>());
        }

        public Task<IReadOnlySet<string>?> RefreshForSubjectAsync(
            ClaimsPrincipal principal, CancellationToken cancellationToken = default) =>
            GetCurrentPermissionsAsync(principal, cancellationToken);
    }
}
