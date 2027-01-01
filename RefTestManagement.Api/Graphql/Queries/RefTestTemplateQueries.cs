using System.Security.Claims;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.RefTestTemplates;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;
using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using Handball.Belgium.RefTestManagement.Application.RefTestTemplates;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate.Authorization;
using HotChocolate.Caching;
using HotChocolate.Resolvers;
using IAuthorizationService = Microsoft.AspNetCore.Authorization.IAuthorizationService;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Queries;

[QueryType]
public static partial class RefTestTemplateQueries
{
    [Authorize(Policy = "live:" + Permissions.Templates.View)]
    [Authorize(Policy = "live:" + Permissions.RefTests.Create)]
    [CacheControl(MaxAge = 0, Scope = CacheControlScope.Private)]
    public static async Task<RefTestTemplatePage> GetRefTestTemplatesAsync(bool inSession, ClaimsPrincipal user,
        IResolverContext context, CancellationToken ct, string? search = null, int offset = 0, int limit = 20)
    {
        SettingsQueries.PreventCaching(context.Service<IHttpContextAccessor>());
        try
        {
            var page = await context.Service<TemplateService>().ListAsync(inSession, search, offset, limit,
                token => RefTestCreationPolicy.TemplateAccessAsync(user, context.Service<IAuthorizationService>(),
                    inSession, false, false, token), ct);
            return new([.. page.Items.Select(RefTestTemplateItem.From)], page.HasMore);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            throw Refusal(ex);
        }
    }

    [Authorize(Policy = "live:" + Permissions.Templates.View)]
    [Authorize(Policy = "live:" + Permissions.RefTests.Create)]
    [CacheControl(MaxAge = 0, Scope = CacheControlScope.Private)]
    public static async Task<RefTestTemplatePreview> PreviewRefTestTemplateAsync(Guid id, string expectedVersion,
        bool inSession, ClaimsPrincipal user, IResolverContext context, CancellationToken ct)
    {
        SettingsQueries.PreventCaching(context.Service<IHttpContextAccessor>());
        try
        {
            var preview = await context.Service<TemplateService>().PreviewAsync(inSession, id,
                RefTestTemplateConfigurationInput.ParseVersion(expectedVersion),
                token => RefTestCreationPolicy.TemplateAccessAsync(user, context.Service<IAuthorizationService>(),
                    inSession, false, true, token), ct);
            return RefTestTemplatePreview.From(preview, inSession);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            throw Refusal(ex);
        }
    }

    private static GraphQLException Refusal(Exception error) => new(ErrorBuilder.New()
        .SetCode(MutationErrorHandling.TemplateCode(error, false))
        .SetMessage("The template request could not be completed.").Build());
}
