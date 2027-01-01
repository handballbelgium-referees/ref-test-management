using System.Security.Claims;
using System.Security.Cryptography;
using Microsoft.AspNetCore.Authentication;

namespace Handball.Belgium.RefTestManagement.Api.Identity;

/// <summary>
/// A browser sign-in has two distinct identifiers. Only the comparison value is
/// visible to the SPA. The independent, HttpOnly cookie prevents a delayed sliding
/// renewal from restoring an older sign-in after the user logs out or switches.
/// </summary>
internal static class StaffSession
{
    internal const string CookieName = "__Host-RTM-StaffBinding";
    private const string Marker = ".staff.marker";
    private const string Binding = ".staff.binding";
    private const string Authority = ".staff.authority";
    private const string Issuer = ".staff.issuer";
    private const string Subject = ".staff.subject";
    private static readonly object CurrentKey = new();
    private static readonly object UnavailableKey = new();
    internal static readonly object SlidingRenewal = new();

    private static CookieOptions Options() => new()
    {
        Path = "/",
        Secure = true,
        HttpOnly = true,
        SameSite = SameSiteMode.Strict,
        IsEssential = true
    };

    internal static void Issue(HttpContext context, AuthenticationProperties properties,
        ClaimsPrincipal principal, string authority)
    {
        var subject = SubjectOf(principal);
        if (subject is null)
            throw new InvalidOperationException("The staff sign-in requires a subject.");

        var binding = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        properties.Items[Binding] = binding;
        properties.Items[Marker] = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        properties.Items[Authority] = authority;
        properties.Items[Subject] = subject.Value;
        properties.Items[Issuer] = subject.Issuer;
        context.Response.Cookies.Append(CookieName, binding, Options());
    }

    private static Claim? SubjectOf(ClaimsPrincipal? principal)
    {
        // Match the permission snapshot identity. Reject ambiguous identities rather
        // than authorizing one subject with a different subject's permissions.
        var subject = principal?.FindFirst("sub") ?? principal?.FindFirst(ClaimTypes.NameIdentifier);
        if (subject?.Subject?.IsAuthenticated != true || string.IsNullOrWhiteSpace(subject.Value))
            return null;
        return principal!.Claims.Any(claim =>
            (claim.Type == "sub" || claim.Type == ClaimTypes.NameIdentifier) &&
            (claim.Value != subject.Value || claim.Issuer != subject.Issuer)) ? null : subject;
    }

    internal static bool Matches(HttpContext context, AuthenticationProperties properties,
        ClaimsPrincipal? principal, string authority)
    {
        var subject = SubjectOf(principal);
        return subject is not null
            && properties.Items.TryGetValue(Authority, out var issuer) && authority == issuer
            && properties.Items.TryGetValue(Subject, out var owner) && subject.Value == owner
            && properties.Items.TryGetValue(Issuer, out var claimIssuer) && subject.Issuer == claimIssuer
            && properties.Items.TryGetValue(Marker, out var marker) && Valid(marker)
            && properties.Items.TryGetValue(Binding, out var binding) && Valid(binding)
            && binding == context.Request.Cookies[CookieName];
    }

    internal static bool Valid(string? value) =>
        value is { Length: 64 } && value.All(char.IsAsciiHexDigitUpper);

    internal static void Accept(HttpContext context, AuthenticationProperties properties) =>
        context.Items[CurrentKey] = properties.Items[Marker];

    internal static string? Current(HttpContext context) => context.Items[CurrentKey] as string;
    internal static void MarkUnavailable(HttpContext context) => context.Items[UnavailableKey] = true;
    internal static bool Unavailable(HttpContext context) => context.Items.ContainsKey(UnavailableKey);
    internal static void Clear(HttpContext context) => context.Response.Cookies.Delete(CookieName, Options());
}
