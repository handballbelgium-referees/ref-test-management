using System.Security.Claims;
using Handball.Belgium.RefTestManagement.Api.Extensions;
using Handball.Belgium.RefTestManagement.Api.Identity;
using Handball.Belgium.RefTestManagement.Api.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Handball.Belgium.RefTestManagement.Api.Controllers;

[Route("[controller]")]
public class AccountController(
    IPermissionSnapshotService permissionSnapshotService,
    IHostEnvironment hostEnvironment,
    IConfiguration configuration,
    OrganizerReturnIntent? returnIntent = null) : Controller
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
    public IActionResult GetUser() => Ok(CurrentUser());

    /// <summary>Read identity and grants from a single authenticated request, even during account changes.</summary>
    [Authorize]
    [HttpGet("Session")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> GetSession(CancellationToken cancellationToken)
    {
        if (User.Identity?.IsAuthenticated != true || string.IsNullOrWhiteSpace(Subject))
            return Unauthorized();

        var permissions = await permissionSnapshotService.GetCurrentPermissionsAsync(User, cancellationToken);
        if (permissions is null)
            return StatusCode(StatusCodes.Status503ServiceUnavailable);

        return Ok(new
        {
            User = CurrentUser(),
            ReturnReference = returnIntent?.Issue(Subject, SubjectClaim!.Issuer),
            Permissions = permissions.OrderBy(permission => permission, StringComparer.OrdinalIgnoreCase).ToArray()
        });
    }

    /// <summary>Only the authenticated caller that committed the receipt may resume navigation.</summary>
    [Authorize]
    [HttpPost("CompleteReturn")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> CompleteReturn([FromServices] OrganizerReturnCompletion completion,
        CancellationToken cancellationToken)
    {
        // Require custom headers so a cross-origin simple request cannot consume a return.
        var accepted = await completion.ClaimAsync(User, Request.Headers["X-Organizer-Return"].ToString(),
            Request.Headers["X-Organizer-Target"].ToString(), cancellationToken);
        return Ok(new { Accepted = accepted });
    }

    private Claim? SubjectClaim => User.FindFirst(ClaimTypes.NameIdentifier) ?? User.FindFirst("sub");
    private string? Subject => SubjectClaim?.Value;

    private object CurrentUser() =>
        new
        {
            Name = User.GetDisplayName(),
            Email = User.GetEmail() is { Length: > 0 } e ? e : null,
            Picture = User.FindFirst("picture")?.Value,
            Sub = Subject
        };
    
    [HttpGet("IsAuthenticated")]
    public ActionResult IsAuthenticated()
    {
        return Ok(User.Identity is { IsAuthenticated: true });
    }
}
