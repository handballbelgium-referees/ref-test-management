using System.Security.Claims;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Persistence;
using Handball.Belgium.RefTestManagement.Security;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Api.Identity;

/// <summary>A single committed insert authorizes at most one navigation across all instances.</summary>
public sealed class OrganizerReturnCompletion(
    OrganizerReturnIntent intent,
    ILivePermissionVerifier permissions,
    IDbContextFactory<RefTestManagementContext> factory,
    TimeProvider clock)
{
    private const string Purpose = "organizer-return.v2";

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

        await using var db = await factory.CreateDbContextAsync(ct);
        if (ticket.Expires <= clock.GetUtcNow()) return false;
        // Never derive identity from the ciphertext encoding, subject, route or browser state.
        var id = OperationReceiptStore.Digest(new { Purpose, ticket.Attempt });
        var store = new OperationReceiptStore(db, id, OperationReceiptStore.Digest(Purpose), ticket.Expires.UtcDateTime);
        store.Stage("consumed");
        try
        {
            return await db.SaveChangesAsync(ct) == 1 && ticket.Expires > clock.GetUtcNow();
        }
        catch (DbUpdateException)
        {
            // Duplicate and uncertain commits are both terminal for this caller.
            return false;
        }
    }
}
