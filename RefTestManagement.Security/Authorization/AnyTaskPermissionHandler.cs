using Microsoft.AspNetCore.Authorization;

namespace Handball.Belgium.RefTestManagement.Security;

/// <summary>
/// Handles <see cref="AnyTaskPermissionRequirement"/>: succeeds when the user holds
/// at least one of the required permissions (OR semantics).
/// Each alternative follows the same explicit-grant rules as an individual policy.
/// </summary>
public sealed class AnyTaskPermissionHandler : AuthorizationHandler<AnyTaskPermissionRequirement>
{
    protected override Task HandleRequirementAsync(
        AuthorizationHandlerContext context,
        AnyTaskPermissionRequirement requirement)
    {
        if (requirement.Permissions.Any(permission => PermissionMatcher.IsSatisfied(context.User, permission)))
            context.Succeed(requirement);

        return Task.CompletedTask;
    }
}
