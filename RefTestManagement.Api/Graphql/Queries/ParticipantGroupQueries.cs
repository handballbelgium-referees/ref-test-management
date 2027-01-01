using System.Security.Claims;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;
using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate.Authorization;
using HotChocolate.Caching;
using HotChocolate.Resolvers;
using IAuthorizationService = Microsoft.AspNetCore.Authorization.IAuthorizationService;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Queries;

[QueryType]
public static partial class ParticipantGroupQueries
{
    [Authorize(Policy = "live:" + Permissions.ParticipantGroups.View)]
    [CacheControl(MaxAge = 0, Scope = CacheControlScope.Private)]
    public static async Task<ParticipantGroupPage> GetParticipantGroupsAsync(ParticipantGroupPurpose purpose,
        ClaimsPrincipal user, IResolverContext context, CancellationToken ct,
        string? search = null, int offset = 0, int limit = 20)
    {
        SettingsQueries.PreventCaching(context.Service<IHttpContextAccessor>());
        try
        {
            var page = await context.Service<ParticipantGroupService>().ListAsync(purpose, search, new(offset, limit),
                token => RefTestCreationPolicy.GroupAccessAsync(user, context.Service<IAuthorizationService>(), purpose, token), ct);
            return new([.. page.Items.Select(ParticipantGroupItem.From)], page.HasMore);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            throw Refusal(ex);
        }
    }

    [Authorize(Policy = "live:" + Permissions.ParticipantGroups.View)]
    [CacheControl(MaxAge = 0, Scope = CacheControlScope.Private)]
    public static async Task<ParticipantGroupMemberPage> GetParticipantGroupMembersAsync(ParticipantGroupPurpose purpose,
        Guid groupId, string expectedVersion, ClaimsPrincipal user, IResolverContext context,
        CancellationToken ct, int offset = 0, int limit = 20)
    {
        SettingsQueries.PreventCaching(context.Service<IHttpContextAccessor>());
        try
        {
            var group = new GroupRevision(groupId, ParticipantGroupInput.Revision(expectedVersion));
            var page = await context.Service<ParticipantGroupService>().MembersAsync(purpose, group, new(offset, limit),
                token => RefTestCreationPolicy.GroupAccessAsync(user, context.Service<IAuthorizationService>(), purpose, token), ct);
            return new([.. page.Items.Select(ParticipantGroupMemberItem.From)], page.HasMore);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            throw Refusal(ex);
        }
    }

    private static GraphQLException Refusal(Exception error) => new(ErrorBuilder.New()
        .SetCode(MutationErrorHandling.GroupCode(error, false))
        .SetMessage("The group request could not be completed.").Build());
}
