using System.Security.Claims;

namespace Handball.Belgium.RefTestManagement.Security;

/// <summary>
/// Decides whether a set of granted permissions satisfies a required permission.
///
/// Mailbox review requires the explicit canonical grant. Ordinary permissions also accept
/// <c>superadmin</c> and a matching namespace wildcard.
/// </summary>
internal static class PermissionMatcher
{
    internal static bool IsSatisfied(ClaimsPrincipal user, string requiredPermission)
    {
        if (string.Equals(requiredPermission, Permissions.Privacy.ReviewMailbox, StringComparison.OrdinalIgnoreCase))
            return user.Identity is ClaimsIdentity { IsAuthenticated: true } identity &&
                identity.HasClaim(TaskPermissionHandler.PermissionClaimType, Permissions.Privacy.ReviewMailbox);

        return IsSatisfied(user.FindAll(TaskPermissionHandler.PermissionClaimType).Select(c => c.Value), requiredPermission);
    }

    internal static bool IsSatisfied(IEnumerable<string> grantedPermissions, string requiredPermission)
    {
        if (string.Equals(requiredPermission, Permissions.Privacy.ReviewMailbox, StringComparison.OrdinalIgnoreCase))
            return grantedPermissions.Contains(Permissions.Privacy.ReviewMailbox, StringComparer.Ordinal);

        var permissions = grantedPermissions as ISet<string>
            ?? grantedPermissions.ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (permissions.Count == 0)
            return false;

        if (permissions.Contains(Permissions.Superadmin))
            return true;

        if (permissions.Contains(requiredPermission))
            return true;

        var colonIndex = requiredPermission.IndexOf(':');
        if (colonIndex <= 0)
            return false;

        var ns = requiredPermission[..colonIndex];
        return permissions.Contains($"{ns}:*");
    }
}
