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

    [Authorize]
    [HttpGet("Logout")]
    public async Task Logout(string returnUrl = "/")
    {
        if (!Url.IsLocalUrl(returnUrl)) returnUrl = "/";

        await HttpContext.SignOutAsync(AuthenticationScheme, new AuthenticationProperties { RedirectUri = returnUrl });
        await HttpContext.SignOutAsync(CookieAuthenticationDefaults.AuthenticationScheme);
    }

    [Authorize]
    [HttpGet("User")]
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
    public ActionResult IsAuthenticated()
    {
        return Ok(User.Identity is { IsAuthenticated: true });
    }
}
