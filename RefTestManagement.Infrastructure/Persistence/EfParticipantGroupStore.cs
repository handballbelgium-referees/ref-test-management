using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Persistence;

public sealed class EfParticipantGroupStore(IDbContextFactory<RefTestManagementContext> factory,
    TimeProvider timeProvider) : IParticipantGroupStore
{
    public async Task<GroupPage> ListAsync(string? search, int offset, int limit, CancellationToken ct)
    {
        ValidatePage(offset, limit);
        if (search?.Length > 100 || search?.Any(char.IsControl) == true) throw Invalid();
        var term = search?.Trim().Normalize().ToUpperInvariant().Normalize();
        await using var db = await factory.CreateDbContextAsync(ct);
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var query = db.ParticipantGroups.AsNoTracking().Where(g => g.RetiredAtUtc == null);
        if (!string.IsNullOrEmpty(term)) query = query.Where(g => g.SearchName.Contains(term));
        var page = await query.OrderBy(g => g.SearchName).ThenBy(g => g.Id)
            .Skip(offset).Take(limit + 1)
            .Select(g => new GroupSummary(g.Id, g.Name, g.Version, g.Members.Count(m => m.ExpiresAtUtc > now)))
            .ToListAsync(ct);
        return new GroupPage(page.Take(limit).ToArray(), page.Count > limit);
    }

    public async Task<GroupMemberPage> MembersAsync(GroupRevision group, int offset, int limit, CancellationToken ct)
    {
        ValidatePage(offset, limit);
        await using var db = await factory.CreateDbContextAsync(ct);
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var active = db.ParticipantGroups.Where(g =>
            g.Id == group.Id && g.Version == group.Version && g.RetiredAtUtc == null);
        var page = await active.SelectMany(g => g.Members).AsNoTracking()
            .Where(m => m.ExpiresAtUtc > now).OrderBy(m => m.Id).Skip(offset).Take(limit + 1)
            .Select(m => new GroupMemberSummary(m.Id, m.Version, m.FirstName, m.LastName, m.Email,
                m.ConfirmedAtUtc, m.ExpiresAtUtc)).ToListAsync(ct);
        if (!await active.AnyAsync(ct)) throw Stale();
        return new GroupMemberPage(page.Take(limit).ToArray(), page.Count > limit);
    }

    public async Task<ParticipantGroup> CreateAsync(string name, CancellationToken ct)
    {
        var group = ParticipantGroup.Create(name, timeProvider.GetUtcNow().UtcDateTime);
        await using var db = await factory.CreateDbContextAsync(ct);
        db.ParticipantGroups.Add(group);
        await SaveAsync(db, group, null, ct);
        return group;
    }

    public async Task<ParticipantGroup> ChangeAsync(ParticipantGroupCommand command, CancellationToken ct)
    {
        await using var db = await factory.CreateDbContextAsync(ct);
        var group = await db.ParticipantGroups.Include(g => g.Members)
            .SingleOrDefaultAsync(g => g.Id == command.Group.Id && g.RetiredAtUtc == null, ct) ?? throw Stale();
        var version = command.Group.Version;
        var now = timeProvider.GetUtcNow().UtcDateTime;
        var member = command.Member.GetValueOrDefault();
        // Capture the affected mailboxes before the aggregate forgets their old values.
        ParticipantContact[] affected = command.Change switch
        {
            ParticipantGroupChange.Retired => group.Members.Select(m => m.Contact).ToArray(),
            ParticipantGroupChange.Removed or ParticipantGroupChange.Corrected =>
                group.Members.Where(m => m.Id == member.Id).Select(m => m.Contact).ToArray(),
            _ => []
        };
        switch (command.Change)
        {
            case ParticipantGroupChange.Renamed:
                group.Rename(version, command.Name ?? throw Invalid(), now);
                break;
            case ParticipantGroupChange.Retired:
                group.Retire(version, now);
                break;
            case ParticipantGroupChange.Added:
                group.Add(version, command.Contact ?? throw Invalid(), command.StorageAuthorized,
                    command.ConfirmDistinct, now);
                break;
            case ParticipantGroupChange.Corrected:
                group.Correct(version, member.Id, member.Version, command.Contact ?? throw Invalid(),
                    command.StorageAuthorized, command.ConfirmDistinct, now);
                break;
            case ParticipantGroupChange.Renewed:
                group.Renew(version, member.Id, member.Version, command.StorageAuthorized, now);
                break;
            case ParticipantGroupChange.Removed:
                group.Remove(version, member.Id, member.Version, now);
                break;
            default:
                throw Invalid();
        }
        if (group.Version != version)
        {
            var added = command.Change is ParticipantGroupChange.Added or ParticipantGroupChange.Corrected
                ? command.Contact : null;
            // The aggregate has validated the confirmation. A namesake at a different address
            // also prompts the editor, so the checkbox alone is never evidence of sharing.
            var sharing = added is not null && command.ConfirmDistinct && group.Members.Any(m =>
                m.ExpiresAtUtc > now && m.Contact.MailboxKey == added.MailboxKey && m.Contact.NameKey != added.NameKey);
            await SaveAsync(db, group, version, ct, affected, added, sharing);
        }
        return group;
    }

    private async Task SaveAsync(RefTestManagementContext db, ParticipantGroup group, long? expected, CancellationToken ct,
        ParticipantContact[]? affected = null, ParticipantContact? added = null, bool sharing = false)
    {
        Guid? eventId = null;
        // A failed save detaches pending events. Retain only the random event id
        // to distinguish our write from another editor winning the same revision.
        db.ChangeTracker.Tracked += (_, args) =>
        {
            if (args.Entry is { State: EntityState.Added, Entity: AuditEvent audit } &&
                audit.Type.StartsWith("ParticipantGroup", StringComparison.Ordinal))
                eventId = audit.Id;
        };
        try
        {
            // A transient error may have occurred after COMMIT. The audit interceptor
            // also clears events on save, so never replay this tracked graph.
            var attempted = false;
            var strategy = db.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(ct, async token =>
            {
                if (attempted) throw new ParticipantGroupException("GROUP_OUTCOME_UNKNOWN");
                attempted = true;
                if (affected is { Length: > 0 } || added is not null)
                {
                    // Version checks arbitrate competing edits. Serialize the write with
                    // mailbox challenge creation and examine remaining targets after removal.
                    await using var tx = await db.Database.BeginTransactionAsync(
                        System.Data.IsolationLevel.Serializable, token);
                    var now = timeProvider.GetUtcNow().UtcDateTime;
                    var addresses = (affected ?? []).Select(c => c.Email);
                    if (added is not null) addresses = addresses.Append(added.Email);
                    await MailboxReviewService.SaveContactChangeAsync(db, addresses, now, token,
                        sharing ? added!.MailboxKey : null);
                    if (affected is { Length: > 0 })
                        await MailboxPrivacyCleanup.AfterRemovalAsync(db, affected, now, token);
                    if (db.ChangeTracker.HasChanges()) await db.SaveChangesAsync(token);
                    await tx.CommitAsync(token);
                    return;
                }
                await db.SaveChangesAsync(token);
            });
        }
        catch (DbUpdateConcurrencyException) when (db.Entry(group).State != EntityState.Unchanged)
        {
            throw Stale();
        }
        catch (DbUpdateException)
        {
            // Audit stream contention may surface before the concurrency token check.
            // Classify only verified conflicts, independent of provider-specific exception text.
            ct.ThrowIfCancellationRequested();
            await using var fresh = await factory.CreateDbContextAsync(ct);
            var active = fresh.ParticipantGroups.AsNoTracking();
            var current = await active.Where(g => g.Id == group.Id).Select(g => (long?)g.Version).SingleOrDefaultAsync(ct);
            // A failure in a post-save callback can follow a successful COMMIT.
            // Never instruct the editor to repeat a mutation in that case.
            if (db.Entry(group).State == EntityState.Unchanged || (expected is null && current is not null) ||
                (eventId.HasValue && await fresh.AuditEvents.AnyAsync(e => e.Id == eventId.Value, ct)))
                throw new ParticipantGroupException("GROUP_OUTCOME_UNKNOWN");
            if (current != expected) throw Stale();
            if (await active.AnyAsync(g => g.Id != group.Id && g.NameKey == group.NameKey, ct))
                throw new ParticipantGroupException("GROUP_NAME_TAKEN");
            throw;
        }
    }

    private static void ValidatePage(int offset, int limit)
    {
        if (offset is < 0 or > int.MaxValue - 50 || limit is < 1 or > 50) throw Invalid();
    }

    private static ParticipantGroupException Stale() => new("GROUP_STALE");
    private static ParticipantGroupException Invalid() => new("GROUP_INVALID");
}
