using System.Globalization;
using System.Security.Claims;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;
using Handball.Belgium.RefTestManagement.Api.Graphql.Queries;
using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate.Authorization;
using HotChocolate.Resolvers;
using IAuthorizationService = Microsoft.AspNetCore.Authorization.IAuthorizationService;
using static Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.ParticipantGroups.ParticipantGroupInput;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.ParticipantGroups;

[MutationType]
public static partial class ParticipantGroupMutations
{
    [Authorize(Policy = "live:" + Permissions.ParticipantGroups.View)]
    [Authorize(Policy = "live:" + Permissions.ParticipantGroups.Edit)]
    public static Task<CreateParticipantGroupPayload> CreateParticipantGroupAsync(
        CreateParticipantGroupInput input, ClaimsPrincipal user, IResolverContext context, CancellationToken ct) =>
        WriteAsync(user, context, ct, (id, version, error) => new CreateParticipantGroupPayload(id, version, error),
            (service, authorize) =>
                service.CreateAsync(input.Name, authorize, ct));

    [Authorize(Policy = "live:" + Permissions.ParticipantGroups.View)]
    [Authorize(Policy = "live:" + Permissions.ParticipantGroups.Edit)]
    public static Task<RenameParticipantGroupPayload> RenameParticipantGroupAsync(
        RenameParticipantGroupInput input, ClaimsPrincipal user, IResolverContext context, CancellationToken ct) =>
        WriteAsync(user, context, ct, (id, version, error) => new RenameParticipantGroupPayload(id, version, error),
            (service, authorize) =>
                service.ChangeAsync(new(new(input.GroupId, Revision(input.ExpectedVersion)),
                    ParticipantGroupChange.Renamed, Name: input.Name), authorize, ct));

    [Authorize(Policy = "live:" + Permissions.ParticipantGroups.View)]
    [Authorize(Policy = "live:" + Permissions.ParticipantGroups.Edit)]
    public static Task<RetireParticipantGroupPayload> RetireParticipantGroupAsync(
        RetireParticipantGroupInput input, ClaimsPrincipal user, IResolverContext context, CancellationToken ct) =>
        WriteAsync(user, context, ct, (id, version, error) => new RetireParticipantGroupPayload(id, version, error),
            (service, authorize) =>
                service.ChangeAsync(new(new(input.GroupId, Revision(input.ExpectedVersion)),
                    ParticipantGroupChange.Retired), authorize, ct));

    [Authorize(Policy = "live:" + Permissions.ParticipantGroups.View)]
    [Authorize(Policy = "live:" + Permissions.ParticipantGroups.Edit)]
    public static Task<AddParticipantGroupMemberPayload> AddParticipantGroupMemberAsync(
        AddParticipantGroupMemberInput input, ClaimsPrincipal user, IResolverContext context, CancellationToken ct) =>
        WriteAsync(user, context, ct, (id, version, error) => new AddParticipantGroupMemberPayload(id, version, error),
            (service, authorize) =>
                service.ChangeAsync(new(new(input.GroupId, Revision(input.ExpectedVersion)),
                    ParticipantGroupChange.Added,
                    Contact: ParticipantContact.Create(input.FirstName, input.LastName, input.Email),
                    StorageAuthorized: input.StorageAuthorized, ConfirmDistinct: input.ConfirmDistinct), authorize, ct));

    [Authorize(Policy = "live:" + Permissions.ParticipantGroups.View)]
    [Authorize(Policy = "live:" + Permissions.ParticipantGroups.Edit)]
    public static Task<CorrectParticipantGroupMemberPayload> CorrectParticipantGroupMemberAsync(
        CorrectParticipantGroupMemberInput input, ClaimsPrincipal user, IResolverContext context, CancellationToken ct) =>
        WriteAsync(user, context, ct, (id, version, error) => new CorrectParticipantGroupMemberPayload(id, version, error),
            (service, authorize) =>
                service.ChangeAsync(new(new(input.GroupId, Revision(input.ExpectedVersion)),
                    ParticipantGroupChange.Corrected,
                    Member: new(input.MemberId, Revision(input.ExpectedMemberVersion)),
                    Contact: ParticipantContact.Create(input.FirstName, input.LastName, input.Email),
                    StorageAuthorized: input.StorageAuthorized, ConfirmDistinct: input.ConfirmDistinct), authorize, ct));

    [Authorize(Policy = "live:" + Permissions.ParticipantGroups.View)]
    [Authorize(Policy = "live:" + Permissions.ParticipantGroups.Edit)]
    public static Task<RemoveParticipantGroupMemberPayload> RemoveParticipantGroupMemberAsync(
        RemoveParticipantGroupMemberInput input, ClaimsPrincipal user, IResolverContext context, CancellationToken ct) =>
        WriteAsync(user, context, ct, (id, version, error) => new RemoveParticipantGroupMemberPayload(id, version, error),
            (service, authorize) =>
                service.ChangeAsync(new(new(input.GroupId, Revision(input.ExpectedVersion)),
                    ParticipantGroupChange.Removed,
                    Member: new(input.MemberId, Revision(input.ExpectedMemberVersion))), authorize, ct));

    [Authorize(Policy = "live:" + Permissions.ParticipantGroups.View)]
    [Authorize(Policy = "live:" + Permissions.ParticipantGroups.Edit)]
    public static Task<RenewParticipantGroupMemberPayload> RenewParticipantGroupMemberAsync(
        RenewParticipantGroupMemberInput input, ClaimsPrincipal user, IResolverContext context, CancellationToken ct) =>
        WriteAsync(user, context, ct, (id, version, error) => new RenewParticipantGroupMemberPayload(id, version, error),
            (service, authorize) =>
                service.ChangeAsync(new(new(input.GroupId, Revision(input.ExpectedVersion)),
                    ParticipantGroupChange.Renewed,
                    Member: new(input.MemberId, Revision(input.ExpectedMemberVersion)),
                    StorageAuthorized: input.StorageAuthorized), authorize, ct));

    private static async Task<T> WriteAsync<T>(ClaimsPrincipal user, IResolverContext context,
        CancellationToken ct, Func<Guid?, string?, string?, T> payload,
        Func<ParticipantGroupService, Func<CancellationToken, Task<ParticipantGroupAccess>>,
            Task<GroupRevision>> execute)
    {
        SettingsQueries.PreventCaching(context.Service<IHttpContextAccessor>());
        try
        {
            // Check the compiled operation so fragments and aliases cannot turn a single
            // confirmed edit into a sequence of writes.
            if (context.Operation.RootSelectionSet.Selections.Length != 1)
                throw new ParticipantGroupException("GROUP_INVALID");

            var group = await execute(context.Service<ParticipantGroupService>(), token =>
                RefTestCreationPolicy.GroupAccessAsync(user, context.Service<IAuthorizationService>(),
                    ParticipantGroupPurpose.Maintenance, token));
            return payload(group.Id, group.Version.ToString(CultureInfo.InvariantCulture), null);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            return payload(null, null, MutationErrorHandling.GroupCode(ex, true));
        }
    }
}
