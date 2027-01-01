using System.Data;
using System.Linq.Expressions;
using System.Runtime.CompilerServices;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.Security;
using Handball.Belgium.RefTestManagement.Infrastructure.Queries;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Services;

public sealed record MailboxReviewSweep(int Due, int Overdue, int Purged, int Failed);

/// <summary>One-time legacy reconciliation and daily recovery. Neither renews a review.</summary>
public sealed class MailboxReviewMaintenance(IDbContextFactory<RefTestManagementContext> factory)
{
    private const int PageSize = 100;
    private const string Stream = "mailbox-review-initialization";
    private const string Completed = "MailboxReviewReconciled";

    private static Task<bool> IsCompleteAsync(RefTestManagementContext db, CancellationToken ct) =>
        db.AuditEvents.AnyAsync(e => e.StreamId == Stream && e.Version == 1 && e.Type == Completed, ct);

    /// <summary>A downgrade can drop private holds while leaving their initialization receipt behind.</summary>
    public static async Task CheckUpgradeAsync(RefTestManagementContext db, CancellationToken ct)
    {
        var applied = (await db.Database.GetAppliedMigrationsAsync(ct)).ToArray();
        // Only SQL Server has a supported initial schema that predates AuditEvents.
        var hasAuditTable = db.Database.ProviderName == "Microsoft.EntityFrameworkCore.SqlServer"
            ? applied.Any(id => id.EndsWith("_ReplaceAuditLogWithAuditEvents", StringComparison.Ordinal))
            : applied.Length > 0;
        if (hasAuditTable && !applied.Any(id => id.EndsWith("_AddMailboxReviewRequirements", StringComparison.Ordinal))
            && await IsCompleteAsync(db, ct))
            throw new InvalidOperationException("Inconsistent mailbox review history. Isolate and reconcile the restored database.");
    }

    /// <summary>Run before opening the API or polling the queue, including on split hosts.</summary>
    public static async Task EnsureReadyAsync(RefTestManagementContext db, CancellationToken ct)
    {
        try
        {
            // Validate actual mapped columns too. A copied history or completion row is insufficient.
            await db.MailboxReviewRequirements.AsNoTracking().Take(1).ToListAsync(ct);
            await db.PersonalDataExportRequests.Select(e => new
                { e.HeldAtUtc, e.MailboxReviewRequirementId, e.PrivatelyHandledAtUtc }).Take(1).ToListAsync(ct);
            await db.PrivacyWithdrawalBatchTargets.Select(t => new
                { t.Authority, t.HeldAtUtc, t.MailboxReviewRequirementId, t.PrivatelyHandledAtUtc }).Take(1).ToListAsync(ct);
            if (await IsCompleteAsync(db, ct)) return;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Do not surface database details during readiness checks.
        }
        throw new InvalidOperationException("Mailbox review is not ready. Complete the isolated --migrate step.");
    }

    /// <summary>
    /// Run with old writers and consumers stopped. Each transaction is restartable. Only the final
    /// receipt permits startup, so a failed scan cannot later be mistaken for an empty deployment.
    /// </summary>
    public static async Task ReconcileAsync(RefTestManagementContext db, DateTime now, CancellationToken ct)
    {
        if (await IsCompleteAsync(db, ct)) return;

        var exams = PrivacyWithdrawalQueries.EligibleRefTests(db.RefTests);
        var retries = db.ExamSessionEntries.Where(e => e.ProtectedMatch != null);
        await foreach (var exam in Pages(exams, t => new { t.Id, t.Email }, t => t.Id, ct))
        {
            var unknown = await db.PrivacyWithdrawalBatchTargets.AnyAsync(t => t.RefTestId == exam.Id &&
                t.Authority == PrivacyWithdrawalAuthority.UnknownLegacy && t.CompletedAt == null &&
                t.HeldAtUtc == null && t.PrivatelyHandledAtUtc == null, ct);
            await InspectAsync(exam.Email, unknown);
        }
        await foreach (var member in Pages(db.ParticipantGroupMembers, m => new { m.Id, m.Email }, m => m.Id, ct))
            await InspectAsync(member.Email, false);

        // These slots have no recoverable identity. Do not equate an isolated retry with
        // sharing or attempt to infer names from the protected match material.
        await foreach (var retry in Pages(retries, e => new { e.Id, e.EmailLookupKey }, e => e.Id, ct))
        {
            if (retry.EmailLookupKey is not { Length: 32 } key)
                throw new InvalidOperationException("A legacy retry requires private reconciliation.");
            await WriteAsync(async token =>
            {
                if (await db.MailboxReviewRequirements.AnyAsync(r => r.EmailLookupKey == key, token)) return;
                if (await ExamSessionRetryCleanupQueries.ForMailbox(db.ExamSessionEntries, key)
                        .Where(e => e.Id != retry.Id).AnyAsync(token))
                    db.MailboxReviewRequirements.Add(MailboxReviewRequirement.Raise(key,
                        MailboxReviewReason.ConflictingRecords, now));
            });
        }

        // A key-only conflict can still have an earlier challenge or delivery. Use the existing
        // recipient only in this transaction to retire its credentials and preserve verified work.
        await foreach (var request in Pages(db.PersonalDataExportRequests.Where(r => r.Email != ""),
                           r => new { r.Id, r.Email }, r => r.Id, ct))
            await InspectAsync(request.Email, false, false);
        await foreach (var challenge in Pages(db.PrivacyWithdrawalChallenges.Where(c => c.Email != ""),
                           c => new { c.Id, c.Email }, c => c.Id, ct))
            await InspectAsync(challenge.Email, false, false);

        await WriteAsync(async token =>
        {
            if (await IsCompleteAsync(db, token)) return;
            db.AuditEvents.Add(new AuditEvent
            {
                StreamId = Stream, Type = Completed, ActorName = "System", Version = 1, Timestamp = now
            });
        });

        async Task InspectAsync(string email, bool unknown, bool identity = true)
        {
            var normalized = PrivacyWithdrawalChallenge.NormalizeEmail(email);
            var key = TokenService.HashBytes(normalized);
            await WriteAsync(async token =>
            {
                var mixed = identity && await ExamSessionRetryCleanupQueries.ForMailbox(db.ExamSessionEntries, key)
                    .AnyAsync(token);
                await MailboxReviewService.StageAsync(db, normalized, now, token,
                    mixed || unknown ? MailboxReviewReason.ConflictingRecords : null);
            });
        }

        Task WriteAsync(Func<CancellationToken, Task> stage) =>
            db.Database.CreateExecutionStrategy().ExecuteAsync(ct, async token =>
            {
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
                try
                {
                    await stage(token);
                    if (db.ChangeTracker.HasChanges()) await db.SaveChangesAsync(token);
                    await tx.CommitAsync(token);
                }
                finally
                {
                    db.ChangeTracker.Clear();
                }
            });
    }

    /// <summary>Call after flushing the last source in its serializable transaction, before final save.</summary>
    public static async Task RemoveOrphanAsync(RefTestManagementContext db, byte[] key, DateTime now,
        CancellationToken ct)
    {
        var row = await db.MailboxReviewRequirements.SingleOrDefaultAsync(r => r.EmailLookupKey == key, ct);
        if (row is not null) await MailboxReviewService.RemoveIfEmptyAsync(db, row, now, ct);
    }

    public async Task<MailboxReviewSweep> SweepAsync(DateTime now, CancellationToken ct)
    {
        int due = 0, overdue = 0, purged = 0, failed = 0;
        await using var scan = await factory.CreateDbContextAsync(ct);
        await foreach (var candidate in Pages(scan.MailboxReviewRequirements, r => r.Id, id => id, ct))
        {
            try
            {
                await using var db = await factory.CreateDbContextAsync(ct);
                var result = await db.Database.CreateExecutionStrategy().ExecuteAsync(ct, async token =>
                {
                    db.ChangeTracker.Clear();
                    await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
                    var current = await db.MailboxReviewRequirements.SingleOrDefaultAsync(r => r.Id == candidate, token);
                    if (current is null) return (Removed: false, Deadline: (DateTime?)null);
                    var removed = await MailboxReviewService.RemoveIfEmptyAsync(db, current, now, token);
                    if (removed) await db.SaveChangesAsync(token);
                    await tx.CommitAsync(token);
                    return (Removed: removed, Deadline: (DateTime?)current.ReviewDueAtUtc);
                });
                if (result.Removed) purged++;
                else if (result.Deadline < now) overdue++;
                else if (result.Deadline == now) due++;
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                // A failed candidate stays protected. Continue from its key, never from an offset.
                failed++;
            }
        }
        return new(due, overdue, purged, failed);
    }

    private static async IAsyncEnumerable<TResult> Pages<T, TResult>(IQueryable<T> query,
        Expression<Func<T, TResult>> project, Func<TResult, Guid> cursor,
        [EnumeratorCancellation] CancellationToken ct) where T : class
    {
        Guid? last = null;
        while (true)
        {
            var rows = last is null ? query : query.Where(r => EF.Property<Guid>(r, "Id").CompareTo(last.Value) > 0);
            var page = await rows.AsNoTracking().OrderBy(r => EF.Property<Guid>(r, "Id"))
                .Select(project).Take(PageSize).ToListAsync(ct);
            foreach (var item in page) yield return item;
            if (page.Count < PageSize) yield break;
            last = cursor(page[^1]);
        }
    }
}
