using System.Security.Claims;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Api.Graphql.Queries;
using Handball.Belgium.RefTestManagement.Api.Identity;
using Handball.Belgium.RefTestManagement.Application.Privacy;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate.Execution;
using HotChocolate.Language;
using HotChocolate.Resolvers;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Privacy;

[MutationType]
public static partial class MailboxReviewMutations
{
    private static readonly object Claimed = new();

    [HotChocolate.Authorization.Authorize(Policy = "live:" + Permissions.Privacy.ReviewMailbox)]
    public static async Task<PreviewMailboxReviewPayload> PreviewMailboxReviewAsync(
        PreviewMailboxReviewInput input, IResolverContext context, CancellationToken ct) =>
        new(await ExecuteAsync(context, (handler, caller) =>
            handler.PreviewAsync(input.Email, input.Action, caller, ct), ct));

    [HotChocolate.Authorization.Authorize(Policy = "live:" + Permissions.Privacy.ReviewMailbox)]
    public static async Task<ApplyMailboxReviewPayload> ApplyMailboxReviewAsync(
        ApplyMailboxReviewInput input, IResolverContext context, CancellationToken ct) =>
        new(await ExecuteAsync(context, (handler, caller) => handler.ApplyAsync(input.Email, input.Action,
            input.Confirmation, input.PrivatelyRecorded, input.AmbiguityResolved, caller, ct), ct));

    private static async Task<MailboxReviewReply> ExecuteAsync(IResolverContext context,
        Func<MailboxReviewHandler, MailboxReviewCaller, Task<MailboxReviewReply>> execute, CancellationToken ct)
    {
        var accessor = context.Service<IHttpContextAccessor>();
        SettingsQueries.PreventCaching(accessor);
        var http = accessor.HttpContext;
        if (http is null || http.User.Identity is not ClaimsIdentity { IsAuthenticated: true } identity ||
            StaffSession.Current(http) is not { } marker || !IsBound(http, marker))
            return new([], ErrorCode: "FORBIDDEN");
        var subject = identity.FindFirst("sub") ?? identity.FindFirst(ClaimTypes.NameIdentifier);
        var issuer = identity.FindFirst("iss")?.Value ?? subject?.Issuer;
        if (string.IsNullOrWhiteSpace(subject?.Value) || string.IsNullOrWhiteSpace(issuer))
            return new([], ErrorCode: "FORBIDDEN");

        try
        {
            if (!TryClaimOneInput(context, http)) return new([], ErrorCode: "INVALID_INPUT");
            var authorization = context.Service<IAuthorizationService>();
            async Task<bool> GrantedAsync(CancellationToken token)
            {
                token.ThrowIfCancellationRequested();
                return IsBound(http, marker) && ReferenceEquals(http.User.Identity, identity) &&
                    (await authorization.AuthorizeAsync(http.User,
                        TaskAuthorizationPolicyProvider.Live(Permissions.Privacy.ReviewMailbox))).Succeeded;
            }

            var protector = context.Service<IDataProtectionProvider>().CreateProtector("RefTestManagement.MailboxReview.v1");
            var caller = new MailboxReviewCaller(JsonSerializer.Serialize(new[] { issuer, subject.Value, marker }),
                GrantedAsync, protector.Protect, protector.Unprotect);
            return await execute(context.Service<MailboxReviewHandler>(), caller);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Protected confirmations, mailboxes and provider diagnostics must stay out of errors.
            return new([], ErrorCode: "REVIEW_UNAVAILABLE");
        }
    }

    private static bool IsBound(HttpContext http, string marker) =>
        StaffSession.Valid(marker) && !StaffSession.Unavailable(http) && StaffSession.Current(http) == marker &&
        !http.Request.Headers.ContainsKey("Authorization") &&
        http.Request.Headers.TryGetValue(StaffSessionBinding.Header, out var supplied) &&
        supplied.Count == 1 && supplied[0] == marker;

    private static bool TryClaimOneInput(IResolverContext context, HttpContext http)
    {
        // Keep private values out of the operation document and its cache. Never read or
        // buffer the request body here. A variable batch can share one compiled operation.
        var operation = context.Operation.Definition;
        if (!HttpMethods.IsPost(http.Request.Method) || !http.Request.HasJsonContentType() ||
            http.Request.ContentLength > 16 * 1024 || context.Operation.RootSelectionSet.Selections.Length != 1 ||
            operation.SelectionSet.Selections is not [FieldNode { Arguments: [{ Value: VariableNode variable }] }] ||
            operation.VariableDefinitions is not [{ DefaultValue: null } definition] ||
            definition.Variable.Name.Value != variable.Name.Value)
            return false;

        var request = context.Services.GetService<IRequestContextAccessor>()?.RequestContext;
        if (request is null || request.Request is VariableBatchRequest || request.VariableValues.Length != 1 ||
            request.RequestIndex > 0) return false;
        lock (http.Items)
            return http.Items.TryAdd(Claimed, true);
    }
}
