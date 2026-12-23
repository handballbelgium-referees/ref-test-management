using System.Security.Claims;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Api.Identity;

/// <summary>One committed first decision governs completion and cancellation across instances.</summary>
public sealed class OrganizerReturnCompletion(
    OrganizerReturnIntent intent,
    ILivePermissionVerifier permissions,
    IDbContextFactory<RefTestManagementContext> factory,
    TimeProvider clock)
{
    private const string Purpose = "organizer-return.v3";
    private const string Consumed = "consumed";
    private const string Canceled = "canceled";

    public async Task<bool> ClaimAsync(ClaimsPrincipal user, string? evidence, string? target, CancellationToken ct)
    {
        var subject = user.FindFirst(ClaimTypes.NameIdentifier) ?? user.FindFirst("sub");
        if (user.Identity?.IsAuthenticated != true || subject is null ||
            intent.Read(evidence, subject.Value, subject.Issuer) is not { } ticket) return false;

        var required = target switch
        {
            "audit" => Permissions.AuditLogs.View,
            "list" => Permissions.RefTests.ViewList,
            "create" => Permissions.RefTests.Create,
            "details" or "questions" => Permissions.RefTests.ViewDetail,
            _ => null
        };
        if (required is null || !await permissions.HasPermissionAsync(user, required, ct)) return false;
        if (target == "questions" &&
            !await permissions.HasPermissionAsync(user, Permissions.RefTests.ViewDetailQuestions, ct)) return false;

        return await DecideAsync(ticket, Consumed, ct);
    }

    /// <summary>A purpose-bound proof can cancel its attempt while the caller is signed out.</summary>
    public async Task<bool> CancelAsync(string? evidence, CancellationToken ct) =>
        intent.ReadCancellation(evidence) is { } ticket && await DecideAsync(ticket, Canceled, ct);

    private async Task<bool> DecideAsync((Guid Attempt, DateTimeOffset Expires) ticket, string outcome,
        CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        if (ticket.Expires <= clock.GetUtcNow()) return false;
        // The two proofs address the same unique key. The receipt contains neither a route nor an owner.
        var id = OperationReceiptStore.Digest(new { Purpose, ticket.Attempt });
        var fingerprint = OperationReceiptStore.Digest(Purpose);
        var store = new OperationReceiptStore(db, id, fingerprint, ticket.Expires.UtcDateTime);
        store.Stage(outcome);
        try
        {
            return await db.SaveChangesAsync(ct) == 1 && ticket.Expires > clock.GetUtcNow();
        }
        catch (DbUpdateException)
        {
            // Only a successful first insert authorizes navigation. An idempotent cancellation
            // can be acknowledged once its existing terminal receipt is seen on a fresh context.
            if (outcome != Canceled || ticket.Expires <= clock.GetUtcNow()) return false;
            await using var verify = await factory.CreateDbContextAsync(ct);
            var reader = new OperationReceiptStore(verify, id, fingerprint, ticket.Expires.UtcDateTime);
            var existing = await reader.ReadAsync(ct);
            return existing is { Outcome: Canceled } && reader.Matches(existing) && ticket.Expires > clock.GetUtcNow();
        }
    }
}
