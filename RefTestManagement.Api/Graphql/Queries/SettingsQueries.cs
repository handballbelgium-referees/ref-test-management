using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate.Authorization;
using HotChocolate.Caching;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Queries;

[QueryType]
public static partial class SettingsQueries
{
    /// <summary>Return the authorized catalog and observed activation, without exposing deployment configuration.</summary>
    [Authorize(Policy = "live:" + Permissions.Settings.View)]
    [CacheControl(MaxAge = 0, Scope = CacheControlScope.Private)]
    public static async Task<ApplicationSettingsDto> GetApplicationSettingsAsync(
        [Service] ISettingsStore store, [Service] SettingsHostStore hosts,
        [Service] IHttpContextAccessor http, [Service] TimeProvider clock, CancellationToken ct)
    {
        PreventCaching(http);
        try
        {
            var current = await store.ReadAsync(ct);
            return ApplicationSettingsDto.From(current, await hosts.StatusAsync(current, ct)) with
            {
                Queues = await FeatureQueues.ObserveAsync(store, clock, ct)
            };
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            throw new GraphQLException(ErrorBuilder.New().SetCode("SETTINGS_UNAVAILABLE")
                .SetMessage("The settings are temporarily unavailable. Try again.").Build());
        }
    }

    internal static void PreventCaching(IHttpContextAccessor http)
    {
        if (http.HttpContext?.Response is { HasStarted: false } response)
            response.OnStarting(() =>
            {
                response.Headers.CacheControl = "private, no-store";
                return Task.CompletedTask;
            });
    }
}
