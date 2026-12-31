using System.Security.Claims;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate.Authorization;
using HotChocolate.Resolvers;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Publication;

[MutationType]
public static partial class PublicationMutations
{
    /// <summary>Confirm a standalone release or replay its authorized receipt.</summary>
    [Authorize(Policy = "live:" + Permissions.RefTests.PublishResults)]
    [Authorize(Policy = "live:" + Permissions.RefTests.ViewDetail)]
    public static Task<PublicationConfirmation> PublishRefTestResultsAsync(
        PublishRefTestResultsInput input, ClaimsPrincipal user, IResolverContext context, CancellationToken cancellationToken) =>
        PublicationPayloads.ResolveAsync(new PublicationScope(input.Id, false, input.Action), user, context,
            (handler, scope) => handler.PublishAsync(scope, input.RequestId, input.Fingerprint, cancellationToken));

    /// <summary>Publish only the eligible completions in the confirmed sitting preview.</summary>
    [Authorize(Policy = "live:" + Permissions.RefTests.PublishResults)]
    [Authorize(Policy = "live:" + Permissions.RefTests.ViewDetail)]
    [Authorize(Policy = "live:" + Permissions.RefTests.ViewExamSession)]
    [Authorize(Policy = "live:" + Permissions.RefTests.ViewList)]
    public static Task<PublicationConfirmation> PublishExamSessionResultsAsync(
        PublishExamSessionResultsInput input, ClaimsPrincipal user, IResolverContext context, CancellationToken cancellationToken) =>
        PublicationPayloads.ResolveAsync(new PublicationScope(input.Id, true, input.Action), user, context,
            (handler, scope) => handler.PublishAsync(scope, input.RequestId, input.Fingerprint, cancellationToken));
}
