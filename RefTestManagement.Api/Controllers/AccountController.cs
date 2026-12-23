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

        var proofs = returnIntent?.Issue(Subject, SubjectClaim!.Issuer);
        return Ok(new
        {
            User = CurrentUser(),
            ReturnReference = proofs?.Reference,
            ReturnCancellation = proofs?.Cancellation,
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
        if (!IsOrganizerReturnRequest()) return Ok(new { Accepted = false });
        var accepted = await completion.ClaimAsync(User, Request.Headers["X-Organizer-Return"].ToString(),
            Request.Headers["X-Organizer-Target"].ToString(), cancellationToken);
        return Ok(new { Accepted = accepted });
    }

    /// <summary>Cancel a pending navigation without granting access to the organizer session.</summary>
    [AllowAnonymous]
    [HttpPost("CancelReturn")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> CancelReturn([FromServices] OrganizerReturnCompletion completion,
        CancellationToken cancellationToken)
    {
        var canceled = IsOrganizerReturnRequest() && await completion.CancelAsync(
            Request.Headers["X-Organizer-Cancellation"].ToString(), cancellationToken);
        return Ok(new { Canceled = canceled });
    }

    private bool IsOrganizerReturnRequest()
    {
        Response.Headers.CacheControl = "no-store";
        if (Request.Headers["X-Organizer-Return-Protocol"].ToString() != "3") return false;
        var origin = Request.Headers.Origin.ToString();
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var caller) ||
            !string.Equals(origin, caller.GetLeftPart(UriPartial.Authority), StringComparison.OrdinalIgnoreCase))
            return false;

        if (Uri.TryCreate($"{Request.Scheme}://{Request.Host}", UriKind.Absolute, out var server) &&
            caller.Scheme == server.Scheme && caller.Port == server.Port &&
            caller.Host.Equals(server.Host, StringComparison.OrdinalIgnoreCase)) return true;

        // Match the existing development CORS allowlist without accepting it in other environments.
        return hostEnvironment.IsDevelopment() && caller.Scheme is "http" or "https" &&
            caller.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase) && caller.Port == 4200;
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
