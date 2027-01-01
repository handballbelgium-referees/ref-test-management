using System.Security.Claims;
using Handball.Belgium.RefTestManagement.Api.Extensions;
using Handball.Belgium.RefTestManagement.Api.Identity;
using Handball.Belgium.RefTestManagement.Api.Services;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Handball.Belgium.RefTestManagement.Api.Controllers;

[Route("[controller]")]
public class AccountController(
    IPermissionSnapshotService permissionSnapshotService,
    IHostEnvironment hostEnvironment,
    IConfiguration configuration) : Controller
{
    /// <summary>The authentication scheme configured for the active identity provider.</summary>
    private string AuthenticationScheme =>
        IdentityProviderSelector.SchemeName(IdentityProviderSelector.Resolve(configuration));

    [HttpGet("Login")]
    public Task Login(string returnUrl = "/")
    {
        if (!Url.IsLocalUrl(returnUrl) && !IsLocalDevelopmentUiUrl(returnUrl)) returnUrl = "/";

        return HttpContext.ChallengeAsync(AuthenticationScheme, new AuthenticationProperties { RedirectUri = returnUrl });
    }

    private bool IsLocalDevelopmentUiUrl(string returnUrl)
    {
        return hostEnvironment.IsDevelopment()
            && Uri.TryCreate(returnUrl, UriKind.Absolute, out var uri)
            && uri.Scheme == Uri.UriSchemeHttp
            && uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            && uri.Port == 4200
            && uri.UserInfo.Length == 0;
    }
    
    [Authorize]
    [HttpGet("Permissions")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetPermissions(CancellationToken cancellationToken)
    {
        var permissions = await permissionSnapshotService.GetCurrentPermissionsAsync(User, cancellationToken);
        if (permissions is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable);

        return Ok(permissions.OrderBy(permission => permission, StringComparer.OrdinalIgnoreCase).ToArray());
    }

    /// <summary>Optional staff actions for this caller. The owning operation performs its own authorization.</summary>
    [Authorize]
    [HttpGet("Capabilities")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetCapabilities([FromServices] FeatureAccess access,
        CancellationToken cancellationToken)
    {
        Response.Headers.CacheControl = "private, no-store";
        if (User.Identity?.IsAuthenticated != true)
            return Unauthorized();

        var version = StaffCapabilities.LegacyVersion;
        if (Request.Query.TryGetValue("version", out var requested))
        {
            if (requested.Count != 1 || requested[0] is not ("2" or "3" or "4"))
                return BadRequest();
            if (requested[0] == "3") version = StaffCapabilities.TemplateVersion;
            if (requested[0] == "4") version = StaffCapabilities.CurrentVersion;
        }

        var permissions = await permissionSnapshotService.GetCurrentPermissionsAsync(User, cancellationToken);
        if (permissions is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable);

        var snapshot = await access.TryReadAsync(cancellationToken);
        if (snapshot is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable);

        return Ok(await StaffCapabilities.ForAsync(permissions, snapshot.Values.Features, version));
    }

    /// <summary>Compare sign-ins without exposing account details or provider credentials.</summary>
    [Authorize]
    [HttpGet("Session")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public IActionResult Session() =>
        StaffSession.Current(HttpContext) is { } marker ? Ok(new { version = 1, marker }) : Unauthorized();

    /// <summary>End the bound local session before navigating to the configured provider.</summary>
    [Authorize]
    [HttpPost("Logout")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Logout()
    {
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
        var provider = IdentityProviderSelector.Resolve(configuration);
        var authority = IdentityProviderSelector.Authority(configuration, provider);
        var clientId = configuration[$"{IdentityProviderSelector.SettingsPath(provider)}:ClientId"];
        var endpoint = IdentityProviderSelector.LogoutUri(authority, clientId ?? string.Empty, provider);
        if (!Uri.TryCreate(endpoint, UriKind.Absolute, out var uri) || !string.IsNullOrEmpty(uri.UserInfo)
            || (uri.Scheme != Uri.UriSchemeHttps && !(hostEnvironment.IsDevelopment() && uri.IsLoopback
                && uri.Scheme == Uri.UriSchemeHttp)))
            return StatusCode(StatusCodes.Status503ServiceUnavailable);

        // Never forward the caller's returnUrl. Only return to a validated browser origin.
        // The development proxy forwards the UI's original loopback origin.
        var destination = endpoint;
        var origin = Request.Headers.Origin.ToString();
        if (Uri.TryCreate(origin, UriKind.Absolute, out var ui) && string.IsNullOrEmpty(ui.UserInfo)
            && (ui.Scheme == Uri.UriSchemeHttps || (hostEnvironment.IsDevelopment() && ui.IsLoopback
                && ui.Scheme == Uri.UriSchemeHttp)))
        {
            var home = ui.GetLeftPart(UriPartial.Authority) + Request.PathBase + "/";
            destination = Microsoft.AspNetCore.WebUtilities.QueryHelpers.AddQueryString(
                endpoint, IdentityProviderSelector.LogoutReturnParameter(provider), home);
        }
        return Ok(new { destination });
    }

    [Authorize]
    [HttpGet("User")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public IActionResult GetUser()
    {
        var user = new
        {
            Name = User.GetDisplayName(),
            Email = User.GetEmail() is { Length: > 0 } e ? e : null,
            Picture = User.FindFirst("picture")?.Value,
            Sub = User.FindFirst(ClaimTypes.NameIdentifier)?.Value
                ?? User.FindFirst("sub")?.Value
        };

        return Ok(user);
    }
    
    [HttpGet("IsAuthenticated")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public ActionResult IsAuthenticated()
    {
        return Ok(User.Identity is { IsAuthenticated: true });
    }
}
