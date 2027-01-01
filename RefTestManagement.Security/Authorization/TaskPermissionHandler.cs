using Microsoft.AspNetCore.Authorization;

namespace Handball.Belgium.RefTestManagement.Security;

/// <summary>
/// Evaluates <see cref="TaskPermissionRequirement"/> against the authenticated user's permission claims.
///
/// <see cref="PermissionMatcher"/> enforces the explicit privacy grant before evaluating
/// ordinary superadmin and wildcard shortcuts.
///
/// Permissions are read from the <c>permissions</c> claim after the API refreshes the user's
/// effective grants from Auth0 Management API. Cookie claims are refreshed before authorization.
/// </summary>
public sealed class TaskPermissionHandler : AuthorizationHandler<TaskPermissionRequirement>
{
    internal const string PermissionClaimType = "permissions";

    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        TaskPermissionRequirement requirement)
    {
        if (PermissionMatcher.IsSatisfied(context.User, requirement.Permission))
            context.Succeed(requirement);

        return Task.CompletedTask;
    }
}
