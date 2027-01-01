using System.Data;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Services;

/// <summary>Expiry is a privacy obligation even if staff access to groups is disabled.</summary>
public sealed class ParticipantGroupPrivacyService(IDbContextFactory<RefTestManagementContext> factory,
    TimeProvider clock)
{
    internal const int PageSize = 50;
    private sealed record Candidate(Guid GroupId, Guid Id, long Version, DateTime ExpiresAtUtc);

    public async Task<(int Expired, int Failed)> ExpireAsync(CancellationToken ct)
    {
        var cutoff = clock.GetUtcNow().UtcDateTime;
        await using var reader = await factory.CreateDbContextAsync(ct);
        var due = reader.ParticipantGroupMembers.AsNoTracking().Where(m => m.ExpiresAtUtc <= cutoff);
        var expired = 0;
        var failed = 0;
        Candidate? cursor = null;
        while (true)
        {
            // Advance past failed candidates too. Offsets would skip rows as each deletion commits.
            var remaining = cursor is null ? due : due.Where(m => m.ExpiresAtUtc > cursor.ExpiresAtUtc ||
                (m.ExpiresAtUtc == cursor.ExpiresAtUtc && m.Id.CompareTo(cursor.Id) > 0));
            var page = await remaining.OrderBy(m => m.ExpiresAtUtc).ThenBy(m => m.Id).Take(PageSize)
                .Select(m => new Candidate(m.GroupId, m.Id, m.Version, m.ExpiresAtUtc)).ToListAsync(ct);

            foreach (var candidate in page)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    if (await reader.Database.CreateExecutionStrategy().ExecuteAsync(
                            token => ExpireMemberAsync(candidate, token), ct))
                        expired++;
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception)
                {
                    // The transaction has rolled back or its outcome is uncertain. Report counts
                    // only and let the next sweep select the row again if it is still due.
                    failed++;
                }
            }

            if (page.Count < PageSize) return (expired, failed);
            cursor = page[^1];
        }
    }

    private async Task<bool> ExpireMemberAsync(Candidate candidate, CancellationToken ct)
    {
        // A retry or competing worker must read current state, never replay a tracked deletion.
        await using var db = await factory.CreateDbContextAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var group = await db.ParticipantGroups.Include(g => g.Members.Where(m => m.Id == candidate.Id))
            .SingleOrDefaultAsync(g => g.Id == candidate.GroupId && g.RetiredAtUtc == null, ct);
        if (group is null || group.Members.SingleOrDefault() is not { } member) return false;
        var now = clock.GetUtcNow().UtcDateTime;
        if (!group.Expire(candidate.Id, candidate.Version, now)) return false;

        await MailboxReviewService.SaveContactChangeAsync(db, [member.Contact.Email], now, ct);
        await MailboxPrivacyCleanup.AfterRemovalAsync(db, [member.Contact], now, ct);
        if (db.ChangeTracker.HasChanges()) await db.SaveChangesAsync(ct);
        await transaction.CommitAsync(ct);
        return true;
    }
}
