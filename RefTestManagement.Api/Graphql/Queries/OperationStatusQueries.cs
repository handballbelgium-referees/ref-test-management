using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Creation;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Email;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;
using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Update;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate.Authorization;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Queries;

public enum OperationReceiptStatus { Unknown, Committed, BatchReview }

[QueryType]
public static partial class OperationStatusQueries
{
    [Authorize(Policy = "live:" + Permissions.RefTests.Create)]
    public static Task<OperationReceiptStatus> GetCreateOperationStatusAsync(
        string key, RefTestManagementContext context, [Service] IHttpContextAccessor accessor,
        [Service] TimeProvider clock, CancellationToken ct) =>
        ReadAsync(nameof(RefTestCreationMutations.CreateRefTestsAsync), key, context, accessor, clock, ct);

    [Authorize(Policy = "live:" + Permissions.RefTests.ExtendTime)]
    public static Task<OperationReceiptStatus> GetExtensionOperationStatusAsync(
        string key, RefTestManagementContext context, [Service] IHttpContextAccessor accessor,
        [Service] TimeProvider clock, CancellationToken ct) =>
        ReadAsync(nameof(RefTestUpdateMutations.ExtendRefTestTimeAsync), key, context, accessor, clock, ct);

    [Authorize(Policy = "live:" + Permissions.RefTests.SendInvitations)]
    public static Task<OperationReceiptStatus> GetInvitationsOperationStatusAsync(
        string key, RefTestManagementContext context, [Service] IHttpContextAccessor accessor,
        [Service] TimeProvider clock, CancellationToken ct) =>
        ReadAsync(nameof(RefTestEmailMutations.SendInvitationsAsync), key, context, accessor, clock, ct);

    [Authorize(Policy = "live:" + Permissions.RefTests.SendResults)]
    public static Task<OperationReceiptStatus> GetResultsOperationStatusAsync(
        string key, RefTestManagementContext context, [Service] IHttpContextAccessor accessor,
        [Service] TimeProvider clock, CancellationToken ct) =>
        ReadAsync(nameof(RefTestEmailMutations.SendResultsAsync), key, context, accessor, clock, ct);

    [Authorize(Policy = "live:" + Permissions.RefTests.SendReport)]
    public static Task<OperationReceiptStatus> GetReportOperationStatusAsync(
        string key, RefTestManagementContext context, [Service] IHttpContextAccessor accessor,
        [Service] TimeProvider clock, CancellationToken ct) =>
        ReadAsync(nameof(RefTestEmailMutations.SendReportAsync), key, context, accessor, clock, ct);

    private static async Task<OperationReceiptStatus> ReadAsync(string operation, string key,
        RefTestManagementContext db, IHttpContextAccessor accessor, TimeProvider clock, CancellationToken ct)
    {
        var http = accessor.HttpContext ?? throw OperationReplay.Failure("INVALID_OPERATION_KEY");
        var (id, _) = OperationReplay.Identify(http, operation, key, clock);
        var now = clock.GetUtcNow().UtcDateTime;
        // Never project an outcome, input fingerprint or target list to the caller.
        var exists = await db.OperationReceipts.AnyAsync(x => x.Id == id && x.ExpiresAt > now, ct);
        if (!exists) return OperationReceiptStatus.Unknown;
        return operation is nameof(RefTestEmailMutations.SendInvitationsAsync) or nameof(RefTestEmailMutations.SendResultsAsync)
            ? OperationReceiptStatus.BatchReview : OperationReceiptStatus.Committed;
    }
}
