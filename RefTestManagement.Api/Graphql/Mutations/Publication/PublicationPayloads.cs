using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Api.Graphql.Subscriptions;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate.Resolvers;
using HotChocolate.Subscriptions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.DataProtection;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Publication;

/// <summary>Use the same actor, purpose, live grants and safe errors on preview, confirmation and replay.</summary>
internal static class PublicationPayloads
{
    internal static async Task<T> ResolveAsync<T>(PublicationScope scope, ClaimsPrincipal user, IResolverContext context,
        Func<PublishResultsHandler, PublicationScope, Task<T>> resolve)
    {
        if (user.Identity is not ClaimsIdentity { IsAuthenticated: true } identity)
            throw Error("REFTEST_PUBLICATION_FORBIDDEN");
        var subject = identity.FindFirst("sub") ?? identity.FindFirst(ClaimTypes.NameIdentifier);
        var issuer = identity.FindFirst("iss")?.Value ?? subject?.Issuer;
        if (string.IsNullOrWhiteSpace(subject?.Value) || string.IsNullOrWhiteSpace(issuer))
            throw Error("REFTEST_PUBLICATION_FORBIDDEN");

        var actor = JsonSerializer.Serialize(new[] { issuer, subject.Value });
        var actorKey = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(actor)));
        var protector = context.Service<IDataProtectionProvider>().CreateProtector(
            "RefTestManagement.PublicationPreview.v1", actorKey);
        var authorization = context.Service<IAuthorizationService>();
        async Task<bool> GrantedAsync(string permission, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            return (await authorization.AuthorizeAsync(user, TaskAuthorizationPolicyProvider.Live(permission))).Succeeded;
        }

        async Task<bool> AuthorizeAsync(bool questions, CancellationToken ct) =>
            await GrantedAsync(Permissions.RefTests.PublishResults, ct) &&
            await GrantedAsync(Permissions.RefTests.ViewDetail, ct) &&
            (!scope.InSession || await GrantedAsync(Permissions.RefTests.ViewExamSession, ct) &&
                await GrantedAsync(Permissions.RefTests.ViewList, ct)) &&
            (!questions || await GrantedAsync(Permissions.RefTests.ViewDetailQuestions, ct));

        var handler = new PublishResultsHandler(() => context.Service<IPublicationUnitOfWork>(),
            context.Services.GetService<EmailConfiguration>() ?? new(), context.Service<TimeProvider>(), actor,
            AuthorizeAsync, protector.Protect, protector.Unprotect,
            (target, ids, ct) => RefreshAsync(context.Service<ITopicEventSender>(), target, ids, ct),
            context.Services.GetService<ISettingsReader>());
        try
        {
            return await resolve(handler, scope);
        }
        catch (PublicationCommandException ex)
        {
            throw Error(ex.Code);
        }
    }

    private static GraphQLException Error(string code) =>
        new(ErrorBuilder.New().SetCode(code).SetMessage("Review the publication preview and permissions.").Build());

    /// <summary>Emit only identifiers after commit. Never broadcast the membership of a sitting on the list feed.</summary>
    internal static async Task RefreshAsync(ITopicEventSender sender, PublicationScope scope,
        IReadOnlyList<Guid> ids, CancellationToken ct)
    {
        var global = scope.InSession
            ? RefTestSubscriptionMessage.Create(new ExamSessionPublicationChanged(scope.Id))
            : RefTestSubscriptionMessage.Create(new RefTestPublicationChanged(scope.Id));
        await sender.SendAsync(RefTestSubscriptionService.GlobalTopic, global, ct);
        foreach (var id in ids)
        {
            var message = scope.InSession
                ? RefTestSubscriptionMessage.Create(new SessionAttemptPublicationChanged(id))
                : RefTestSubscriptionMessage.Create(new RefTestPublicationChanged(id));
            await sender.SendAsync(id.ToString(), message, ct);
        }
    }
}
