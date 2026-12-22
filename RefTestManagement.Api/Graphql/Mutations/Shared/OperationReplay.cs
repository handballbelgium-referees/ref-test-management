using System.Security.Claims;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;

/// <summary>Called inside authorized resolvers, never ahead of the live permission check.</summary>
internal static class OperationReplay
{
    internal static async Task<(OperationReceiptStore? Store, string? Outcome)> OpenAsync<T>(
        IHttpContextAccessor? accessor, RefTestManagementContext context, string operation, T input,
        CancellationToken ct, TimeProvider? clock = null)
    {
        var http = accessor?.HttpContext;
        if (http is null || !http.Request.Headers.TryGetValue("Idempotency-Key", out var header))
        {
            if (http?.Request.Query.ContainsKey("requireOperationKey") == true)
                throw Failure("INVALID_OPERATION_KEY");
            return (null, null); // Backward compatibility for existing clients.
        }

        var (id, expires) = Identify(http, operation, header.ToString(), clock);
        var store = new OperationReceiptStore(context, id, OperationReceiptStore.Digest(input), expires);
        var receipt = await store.ReadAsync(ct);
        if (receipt != null && !store.Matches(receipt))
            throw Failure("OPERATION_INPUT_CHANGED");
        return (store, receipt?.Outcome);
    }

    internal static (string Id, DateTime Expires) Identify(
        HttpContext http, string operation, string key, TimeProvider? clock)
    {
        var subject = http.User.FindFirst("sub") ?? http.User.FindFirst(ClaimTypes.NameIdentifier);
        var now = (clock ?? TimeProvider.System).GetUtcNow().ToUnixTimeMilliseconds();
        if (subject == null || string.IsNullOrWhiteSpace(subject.Value) ||
            key.Length != 50 || key[13] != '.' || !long.TryParse(key[..13], out var issued) ||
            !Guid.TryParseExact(key[14..], "D", out _) ||
            issued <= now - 86_400_000 || issued > now + 300_000)
            throw Failure("INVALID_OPERATION_KEY");

        var id = OperationReceiptStore.Digest(new { subject.Issuer, subject.Value, operation, key });
        return (id, DateTimeOffset.FromUnixTimeMilliseconds(issued).UtcDateTime.AddDays(1));
    }

    // Unique keys serialize simultaneous first attempts. Read the committed winner
    // without reusing any tracked changes from the rolled-back request.
    internal static async Task<string> RecoverAsync(RefTestManagementContext context,
        OperationReceiptStore store, CancellationToken ct)
    {
        context.ChangeTracker.Clear();
        var winner = await store.ReadAsync(ct);
        if (winner == null) throw Failure("OPERATION_OUTCOME_UNKNOWN");
        if (!store.Matches(winner)) throw Failure("OPERATION_INPUT_CHANGED");
        return winner.Outcome;
    }

    internal static GraphQLException Failure(string code) =>
        new(ErrorBuilder.New().SetCode(code).SetMessage("Check the operation status before resubmitting.").Build());
}
