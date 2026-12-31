using System.Globalization;
using System.Security.Claims;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Api.Graphql.Queries;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate.Resolvers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Settings;

[MutationType]
public static partial class SettingsMutations
{
    /// <summary>Validate the entire candidate before asking staff to confirm.</summary>
    [HotChocolate.Authorization.Authorize(Policy = "live:" + Permissions.Settings.View)]
    [HotChocolate.Authorization.Authorize(Policy = "live:" + Permissions.Settings.Edit)]
    public static Task<PreviewApplicationSettingsPayload> PreviewApplicationSettingsAsync(
        PreviewApplicationSettingsInput input, ClaimsPrincipal user, IResolverContext context, CancellationToken ct) =>
        ExecuteAsync<PreviewApplicationSettingsPayload>(user, context, async handler =>
        {
            var (revision, changes) = ApplicationSettingChangeInput.Validate(input.Revision, input.Changes);
            return PreviewApplicationSettingsPayload.From(await handler.PreviewAsync(revision, changes, ct), changes);
        }, (code, id) => new(null, null, [], code, id), ct);

    /// <summary>Reauthorize, recompute and commit the reviewed set of edits in a single write.</summary>
    [HotChocolate.Authorization.Authorize(Policy = "live:" + Permissions.Settings.View)]
    [HotChocolate.Authorization.Authorize(Policy = "live:" + Permissions.Settings.Edit)]
    public static Task<ApplyApplicationSettingsPayload> ApplyApplicationSettingsAsync(
        ApplyApplicationSettingsInput input, ClaimsPrincipal user, IResolverContext context, CancellationToken ct) =>
        ExecuteAsync<ApplyApplicationSettingsPayload>(user, context, async handler =>
        {
            var (revision, changes) = ApplicationSettingChangeInput.Validate(input.Revision, input.Changes);
            if (input.Confirmation.Length is 0 or > 4096)
                throw new SettingsValidationException("INVALID_PREVIEW");
            var result = await handler.ApplyAsync(revision, changes, input.Confirmation, ct);
            return new(result.Revision.ToString(CultureInfo.InvariantCulture), null, null);
        }, (code, id) => new(null, code, id), ct);

    private static async Task<T> ExecuteAsync<T>(ClaimsPrincipal user, IResolverContext context,
        Func<ChangeSettingsHandler, Task<T>> execute, Func<string, SettingId?, T> failure, CancellationToken ct)
    {
        SettingsQueries.PreventCaching(context.Service<IHttpContextAccessor>());
        if (user.Identity is not ClaimsIdentity { IsAuthenticated: true } identity)
            return failure("FORBIDDEN", null);
        var subject = identity.FindFirst("sub") ?? identity.FindFirst(ClaimTypes.NameIdentifier);
        var issuer = identity.FindFirst("iss")?.Value ?? subject?.Issuer;
        if (string.IsNullOrWhiteSpace(subject?.Value) || string.IsNullOrWhiteSpace(issuer))
            return failure("FORBIDDEN", null);

        try
        {
            var authorization = context.Service<IAuthorizationService>();
            async Task<bool> GrantedAsync(CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                return (await authorization.AuthorizeAsync(user, TaskAuthorizationPolicyProvider.Live(Permissions.Settings.View))).Succeeded &&
                    (await authorization.AuthorizeAsync(user, TaskAuthorizationPolicyProvider.Live(Permissions.Settings.Edit))).Succeeded;
            }

            var protector = context.Service<IDataProtectionProvider>().CreateProtector("RefTestManagement.ApplicationSettings.v1");
            var handler = new ChangeSettingsHandler(context.Service<ISettingsStore>(), context.Service<TimeProvider>(),
                JsonSerializer.Serialize(new[] { issuer, subject.Value }), GrantedAsync, protector.Protect, protector.Unprotect,
                context.Service<SettingsHostStore>().StatusAsync);
            return await execute(handler);
        }
        catch (SettingsValidationException ex)
        {
            return failure(ex.Code, ex.Id);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Neither the protected confirmation nor provider exceptions belong in the response or logs.
            return failure("SETTINGS_UNAVAILABLE", null);
        }
    }
}
