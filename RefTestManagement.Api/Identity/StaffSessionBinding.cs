using Handball.Belgium.RefTestManagement.Api.Controllers;
using Microsoft.AspNetCore.Authentication.Cookies;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Mvc.Controllers;

namespace Handball.Belgium.RefTestManagement.Api.Identity;

/// <summary>
/// Select the caller before GraphQL creates its request state. Anonymous participant
/// calls never refresh a coincidental staff cookie. Names of operations are irrelevant.
/// </summary>
internal static class StaffSessionBinding
{
    internal const string Header = "X-RTM-Staff-Session";
    internal sealed class GraphQLEndpoint;
    internal static readonly GraphQLEndpoint GraphQL = new();
    private const string BrowserOrBearer = "StaffOrPublic";

    private static bool IsGraphQL(HttpContext context) =>
        context.GetEndpoint()?.Metadata.GetMetadata<GraphQLEndpoint>() != null;

    private static string? AccountAction(HttpContext context)
    {
        var action = context.GetEndpoint()?.Metadata.GetMetadata<ControllerActionDescriptor>();
        return action?.ControllerTypeInfo.AsType() == typeof(AccountController) ? action.MethodInfo.Name : null;
    }

    internal static bool IsAccount(HttpContext context) => AccountAction(context) != null;

    internal static void AddStaffSessionBinding(this IServiceCollection services)
    {
        services.AddAuthentication(options => options.DefaultAuthenticateScheme = BrowserOrBearer)
            .AddPolicyScheme(BrowserOrBearer, null, options =>
            {
                options.ForwardDefaultSelector = context =>
                    IsGraphQL(context) && !context.Request.Headers.ContainsKey(Header)
                        ? JwtBearerDefaults.AuthenticationScheme
                        : CookieAuthenticationDefaults.AuthenticationScheme;
            });

        services.PostConfigure<CookieAuthenticationOptions>(CookieAuthenticationDefaults.AuthenticationScheme, options =>
        {
            var validate = options.Events.OnValidatePrincipal;
            options.Events.OnValidatePrincipal = context =>
            {
                if (AccountAction(context.HttpContext) != nameof(AccountController.Logout))
                    return validate(context);

                // Sign-out must work during a provider outage. The cookie handler has
                // already checked ticket integrity and expiry. Never refresh on this path.
                var config = context.HttpContext.RequestServices.GetRequiredService<IConfiguration>();
                var authority = IdentityProviderSelector.Authority(config, IdentityProviderSelector.Resolve(config));
                if (StaffSession.Matches(context.HttpContext, context.Properties, context.Principal, authority))
                    StaffSession.Accept(context.HttpContext, context.Properties);
                else
                    context.RejectPrincipal();
                return Task.CompletedTask;
            };
        });
    }

    internal static void UseStaffSessionBinding(this WebApplication app, bool enableRateLimiting = false)
    {
        app.Use(async (context, next) =>
        {
            var headers = context.Request.Headers;
            var account = AccountAction(context);
            var graph = IsGraphQL(context);
            var supplied = headers.ContainsKey(Header);
            if (account != null || graph)
            {
                context.Response.OnStarting(() =>
                {
                    context.Response.Headers.CacheControl = "private, no-store";
                    return Task.CompletedTask;
                });
                if ((account != null || supplied) && account != nameof(AccountController.Login)
                    && !SameOrigin(context, app.Environment))
                {
                    context.Response.StatusCode = StatusCodes.Status403Forbidden;
                    return;
                }
                if (headers.ContainsKey("Authorization") && (supplied || account != null))
                {
                    context.Response.StatusCode = StatusCodes.Status409Conflict;
                    return;
                }
            }

            await next();
        });

        if (enableRateLimiting)
            app.UseRateLimiter();

        app.UseAuthentication();

        app.Use(async (context, next) =>
        {
            var account = AccountAction(context);
            var graph = IsGraphQL(context);
            var headers = context.Request.Headers;
            if (graph && !headers.ContainsKey(Header))
            {
                if (headers.ContainsKey("Authorization") && context.User.Identity?.IsAuthenticated != true)
                {
                    context.Response.StatusCode = StatusCodes.Status401Unauthorized;
                    return;
                }
            }
            else if (graph || account is not (null or nameof(AccountController.Login) or nameof(AccountController.IsAuthenticated)))
            {
                var current = StaffSession.Current(context);
                if (current == null || context.User.Identity?.IsAuthenticated != true)
                {
                    context.Response.StatusCode = StaffSession.Unavailable(context)
                        ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status401Unauthorized;
                    return;
                }
                if (account != nameof(AccountController.Session) &&
                    (!headers.TryGetValue(Header, out var expected) || expected.Count != 1 || expected[0] != current))
                {
                    context.Response.StatusCode = StatusCodes.Status409Conflict;
                    return;
                }
            }

            await next();
        });
    }

    private static bool SameOrigin(HttpContext context, IWebHostEnvironment environment)
    {
        var request = context.Request;
        if (request.Headers.TryGetValue("Sec-Fetch-Site", out var site) && site != "same-origin")
            return false;
        if (!request.Headers.TryGetValue("Origin", out var origin))
            return true;
        if (origin.Count != 1)
            return false;
        if (string.Equals(origin[0], $"{request.Scheme}://{request.Host}", StringComparison.OrdinalIgnoreCase))
            return true;

        // Angular's same-origin development proxy rewrites Host to the HTTPS API.
        return environment.IsDevelopment() && site == "same-origin" && request.Host.Host == "localhost"
            && origin[0] is "http://localhost:4200" or "https://localhost:4200";
    }
}
