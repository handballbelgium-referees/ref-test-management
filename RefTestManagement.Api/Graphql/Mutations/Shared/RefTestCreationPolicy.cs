using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Handball.Belgium.RefTestManagement.Api.Extensions;
using Handball.Belgium.RefTestManagement.Application.ExamSessions;
using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Application.RefTestTemplates;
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

    internal static async Task<ParticipantGroupAccess> GroupAccessAsync(ClaimsPrincipal user,
        IAuthorizationService authorization, ParticipantGroupPurpose purpose, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (user.Identity is not ClaimsIdentity { IsAuthenticated: true } identity ||
            string.IsNullOrWhiteSpace((identity.FindFirst("sub") ?? identity.FindFirst(ClaimTypes.NameIdentifier))?.Value))
            return new(false, false, false, false, true);

        Task<bool> Granted(string grant) => CanOverrideAsync(user, authorization, grant);
        var view = await Granted(Permissions.ParticipantGroups.View);
        var maintenance = purpose == ParticipantGroupPurpose.Maintenance;
        var create = view && !maintenance && await Granted(Permissions.RefTests.Create);
        return new(view, view && maintenance && await Granted(Permissions.ParticipantGroups.Edit),
            create, create && purpose == ParticipantGroupPurpose.Session && await Granted(Permissions.RefTests.CreateExamSession),
            !create || !await Granted(Permissions.RefTests.Approve));
    }

    /// <summary>Reauthorize the source, destination and requested rule overrides before a grouped write.</summary>
    internal static async Task<ParticipantGroupAccess> CreationAccessAsync(ClaimsPrincipal? user,
        IAuthorizationService? authorization, ParticipantGroupPurpose purpose, bool customScoring,
        bool customPublication, CancellationToken ct)
    {
        if (user is null || authorization is null)
            throw new GroupRosterException(GroupRosterException.Unavailable);
        var access = await GroupAccessAsync(user, authorization, purpose, ct);
        if ((customScoring && !await CanOverrideScoringAsync(user, authorization)) ||
            (customPublication && !await CanOverridePublicationAsync(user, authorization)))
            throw new GroupRosterException(GroupRosterException.Unavailable);
        return access;
    }

    internal static ExamSessionOrganizer Resolve(ClaimsPrincipal? user)
    {
        var grants = user.GetPermissions();
        var canApprove = grants.Contains(Permissions.RefTests.Approve) ||
            grants.Contains(Permissions.RefTests.All) || grants.Contains(Permissions.Superadmin);
        return new ExamSessionOrganizer(user.GetDisplayName(), user.GetEmail(), !canApprove);
    }

    /// <summary>Repeat live checks after remote work. Never treat a cached approval grant as current.</summary>
    internal static async Task<TemplateAccess> TemplateAccessAsync(ClaimsPrincipal user,
        IAuthorizationService authorization, bool inSession, bool write, bool options, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (user.Identity is not ClaimsIdentity { IsAuthenticated: true } identity ||
            string.IsNullOrWhiteSpace((identity.FindFirst("sub") ?? identity.FindFirst(ClaimTypes.NameIdentifier))?.Value))
            throw new TemplateException("TEMPLATE_FORBIDDEN");

        Task<bool> Granted(string grant) => CanOverrideAsync(user, authorization, grant);
        var view = await Granted(Permissions.Templates.View);
        var create = view && await Granted(Permissions.RefTests.Create);
        var session = create && inSession && await Granted(Permissions.RefTests.CreateExamSession);
        var edit = create && write && await Granted(Permissions.Templates.Edit);
        if (!create || inSession && !session || write && !edit)
            throw new TemplateException("TEMPLATE_FORBIDDEN");

        var access = new TemplateAccess(view, edit, create, session,
            !await Granted(Permissions.RefTests.Approve),
            options && await Granted(Permissions.Questions.View),
            options && await CanOverrideScoringAsync(user, authorization),
            options && await CanOverridePublicationAsync(user, authorization));
        ct.ThrowIfCancellationRequested();
        return access;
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
