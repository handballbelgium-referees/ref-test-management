using System.Security.Claims;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate.Authorization;
using HotChocolate.Resolvers;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Update;

[MutationType]
public static partial class RefTestScheduleMutations
{
    /// <summary>Review or confirm an eligible standalone attempt or a post-lock individual override.</summary>
    [Authorize(Policy = "live:" + Permissions.RefTests.Reschedule)]
    [Authorize(Policy = "live:" + Permissions.RefTests.ViewDetail)]
    public static Task<ScheduleChangePayload> RescheduleRefTestAsync(
        RescheduleRefTestInput input, ClaimsPrincipal user, IResolverContext context, CancellationToken cancellationToken) =>
        SubmitAsync(new RescheduleRefTestsCommand(input.Id, input.ExpectedVersion, input.Schedule.ToRequest(),
            input.PreviewFingerprint, IsExamSession: false, input.AcknowledgeReopening), user, context, cancellationToken);

    /// <summary>Review or confirm a sitting's schedule before the first successful start.</summary>
    [Authorize(Policy = "live:" + Permissions.RefTests.RescheduleExamSession)]
    [Authorize(Policy = "live:" + Permissions.RefTests.ViewExamSession)]
    [Authorize(Policy = "live:" + Permissions.RefTests.ViewList)]
    public static Task<ScheduleChangePayload> RescheduleExamSessionAsync(
        RescheduleExamSessionInput input, ClaimsPrincipal user, IResolverContext context, CancellationToken cancellationToken) =>
        SubmitAsync(new RescheduleRefTestsCommand(input.Id, input.ExpectedVersion, input.Schedule.ToRequest(),
            input.PreviewFingerprint, IsExamSession: true, input.AcknowledgeReopening), user, context, cancellationToken);

    private static async Task<ScheduleChangePayload> SubmitAsync(RescheduleRefTestsCommand command,
        ClaimsPrincipal user, IResolverContext context, CancellationToken cancellationToken)
    {
        // A preview grants no authority. Confirm the full set of permissions again at the write boundary.
        var verifier = context.Service<ILivePermissionVerifier>();
        async Task<bool> AuthorizeAsync(CancellationToken ct) => command.IsExamSession
            ? await verifier.HasPermissionAsync(user, Permissions.RefTests.RescheduleExamSession, ct)
              && await verifier.HasPermissionAsync(user, Permissions.RefTests.ViewExamSession, ct)
              && await verifier.HasPermissionAsync(user, Permissions.RefTests.ViewList, ct)
            : await verifier.HasPermissionAsync(user, Permissions.RefTests.Reschedule, ct)
              && await verifier.HasPermissionAsync(user, Permissions.RefTests.ViewDetail, ct);

        var current = await MutationErrorHandling.RequireFeaturesAsync(context.Services.GetService<FeatureAccess>(),
            1, cancellationToken, command.IsExamSession ? SettingId.FeatureMoveSessionWindow : SettingId.FeatureMoveAttemptWindow);
        var handler = new RescheduleRefTestsHandler(context.Service<IRefTestScheduleUnitOfWork>(),
            context.Service<IRefTestSubscriptionService>(), context.Service<TimeProvider>(),
            context.Service<RefTestExpirationConfiguration>(), AuthorizeAsync, current.Values.Features);
        return ScheduleChangePayload.From(await handler.HandleAsync(command, cancellationToken));
    }
}
