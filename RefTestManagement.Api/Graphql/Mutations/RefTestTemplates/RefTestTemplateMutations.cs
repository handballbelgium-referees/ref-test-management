using System.Globalization;
using System.Security.Claims;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;
using Handball.Belgium.RefTestManagement.Api.Graphql.Queries;
using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.RefTestTemplates;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate.Authorization;
using HotChocolate.Resolvers;
using IAuthorizationService = Microsoft.AspNetCore.Authorization.IAuthorizationService;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.RefTestTemplates;

[MutationType]
public static partial class RefTestTemplateMutations
{
    [Authorize(Policy = "live:" + Permissions.Templates.View)]
    [Authorize(Policy = "live:" + Permissions.Templates.Edit)]
    [Authorize(Policy = "live:" + Permissions.RefTests.Create)]
    public static Task<CreateRefTestTemplatePayload> CreateRefTestTemplateAsync(CreateRefTestTemplateInput input,
        ClaimsPrincipal user, IResolverContext context, CancellationToken ct) =>
        WriteAsync<CreateRefTestTemplatePayload>(user, context, input.InSession, true,
            (service, authorize) => service.CreateAsync(input.InSession, input.Name, input.Configuration.ToConfiguration(),
                input.ExpectedCreationMarker, authorize, ct),
            (id, version, error, problems) => new(id, version, error, problems), ct);

    [Authorize(Policy = "live:" + Permissions.Templates.View)]
    [Authorize(Policy = "live:" + Permissions.Templates.Edit)]
    [Authorize(Policy = "live:" + Permissions.RefTests.Create)]
    public static Task<UpdateRefTestTemplatePayload> UpdateRefTestTemplateAsync(UpdateRefTestTemplateInput input,
        ClaimsPrincipal user, IResolverContext context, CancellationToken ct) =>
        WriteAsync<UpdateRefTestTemplatePayload>(user, context, input.InSession, true,
            (service, authorize) => service.UpdateAsync(input.InSession, input.Id,
                RefTestTemplateConfigurationInput.ParseVersion(input.ExpectedVersion), input.Name,
                input.Configuration.ToConfiguration(), input.ExpectedCreationMarker, authorize, ct),
            (id, version, error, problems) => new(id, version, error, problems), ct);

    [Authorize(Policy = "live:" + Permissions.Templates.View)]
    [Authorize(Policy = "live:" + Permissions.Templates.Edit)]
    [Authorize(Policy = "live:" + Permissions.RefTests.Create)]
    public static Task<RetireRefTestTemplatePayload> RetireRefTestTemplateAsync(RetireRefTestTemplateInput input,
        ClaimsPrincipal user, IResolverContext context, CancellationToken ct) =>
        WriteAsync<RetireRefTestTemplatePayload>(user, context, input.InSession, false,
            (service, authorize) => service.RetireAsync(input.InSession, input.Id,
                RefTestTemplateConfigurationInput.ParseVersion(input.ExpectedVersion), authorize, ct),
            (id, version, error, problems) => new(id, version, error, problems), ct);

    private static async Task<T> WriteAsync<T>(ClaimsPrincipal user, IResolverContext context,
        bool inSession, bool options, Func<TemplateService, Func<CancellationToken, Task<TemplateAccess>>,
            Task<TemplateSummary>> execute,
        Func<Guid?, string?, string?, IReadOnlyList<RefTestTemplateProblem>, T> payload, CancellationToken ct)
    {
        SettingsQueries.PreventCaching(context.Service<IHttpContextAccessor>());
        try
        {
            var result = await execute(context.Service<TemplateService>(), token =>
                RefTestCreationPolicy.TemplateAccessAsync(user, context.Service<IAuthorizationService>(),
                    inSession, true, options, token));
            return payload(result.Id, result.Version.ToString(CultureInfo.InvariantCulture), null, []);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var code = MutationErrorHandling.TemplateCode(ex, true);
            return payload(null, null, code, ex is TemplateException refusal && code == refusal.Code
                ? [.. refusal.Problems.Select(RefTestTemplateProblem.From)] : []);
        }
    }
}
