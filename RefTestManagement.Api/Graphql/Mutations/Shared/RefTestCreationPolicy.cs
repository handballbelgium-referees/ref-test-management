using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Handball.Belgium.RefTestManagement.Api.Extensions;
using Handball.Belgium.RefTestManagement.Application.ExamSessions;
using Handball.Belgium.RefTestManagement.Security;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;

/// <summary>Derive attribution and the approval workflow from the staff principal alone.</summary>
internal static class RefTestCreationPolicy
{
    internal static Task<bool> CanOverrideScoringAsync(ClaimsPrincipal? user,
        IAuthorizationService? authorization) =>
        CanOverrideAsync(user, authorization, Permissions.RefTests.ConfigureScoring);

    internal static Task<bool> CanOverridePublicationAsync(ClaimsPrincipal? user,
        IAuthorizationService? authorization) =>
        CanOverrideAsync(user, authorization, Permissions.RefTests.ConfigurePublication);

    private static async Task<bool> CanOverrideAsync(ClaimsPrincipal? user,
        IAuthorizationService? authorization, string permission) =>
        user?.Identity?.IsAuthenticated == true && authorization is not null &&
        (await authorization.AuthorizeAsync(user, "live:" + permission)).Succeeded;

    internal static ExamSessionOrganizer Resolve(ClaimsPrincipal? user)
    {
        var grants = user.GetPermissions();
        var canApprove = grants.Contains(Permissions.RefTests.Approve) ||
            grants.Contains(Permissions.RefTests.All) || grants.Contains(Permissions.Superadmin);
        return new ExamSessionOrganizer(user.GetDisplayName(), user.GetEmail(), !canApprove);
    }

    /// <summary>
    /// Session writes also confirm approval rights live. A stale grant must never turn a
    /// pending-approval batch into immediate invitations, including on an addition or retry.
    /// </summary>
    internal static async Task<ExamSessionOrganizer> ResolveForSessionAsync(
        ClaimsPrincipal user, ILivePermissionVerifier verifier, CancellationToken cancellationToken)
    {
        var creator = Resolve(user);
        if (!creator.RequiresApproval &&
            !await verifier.HasPermissionAsync(user, Permissions.RefTests.Approve, cancellationToken))
            return creator with { RequiresApproval = true };

        return creator;
    }
}
