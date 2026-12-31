using System.Security.Claims;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Publication;
using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate.Authorization;
using HotChocolate.Resolvers;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Queries;

[QueryType]
public static partial class PublicationQueries
{
    /// <summary>Review the consequences of publishing one standalone attempt.</summary>
    [Authorize(Policy = "live:" + Permissions.RefTests.PublishResults)]
    [Authorize(Policy = "live:" + Permissions.RefTests.ViewDetail)]
    public static Task<PublicationPreview> PreviewRefTestPublicationAsync(
        [ID<RefTestDto>] Guid id, ReleaseAction action, ClaimsPrincipal user, IResolverContext context,
        CancellationToken cancellationToken, int first = 20, int offset = 0, string? fingerprint = null) =>
        PublicationPayloads.ResolveAsync(new PublicationScope(id, false, action), user, context,
            (handler, scope) => handler.PreviewAsync(scope, first, offset, cancellationToken, fingerprint));

    /// <summary>Review the full sitting and page through active attempts. Excluded identities are omitted.</summary>
    [Authorize(Policy = "live:" + Permissions.RefTests.PublishResults)]
    [Authorize(Policy = "live:" + Permissions.RefTests.ViewDetail)]
    [Authorize(Policy = "live:" + Permissions.RefTests.ViewExamSession)]
    [Authorize(Policy = "live:" + Permissions.RefTests.ViewList)]
    public static Task<PublicationPreview> PreviewExamSessionPublicationAsync(
        Guid id, ReleaseAction action, ClaimsPrincipal user, IResolverContext context,
        CancellationToken cancellationToken, int first = 20, int offset = 0, string? fingerprint = null) =>
        PublicationPayloads.ResolveAsync(new PublicationScope(id, true, action), user, context,
            (handler, scope) => handler.PreviewAsync(scope, first, offset, cancellationToken, fingerprint));
}
