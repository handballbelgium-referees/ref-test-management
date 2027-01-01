using System.Data;
using Handball.Belgium.RefTestManagement.Application.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Persistence;

/// <summary>One reviewed selection and one save on the destination unit's own context.</summary>
internal sealed class EfGroupRosterAdmission(RefTestManagementContext db, TimeProvider clock)
{
    private GroupRosterSelection? _selection;
    private Func<CancellationToken, Task>? _reauthorize;

    internal async Task PrepareAsync(GroupRosterSelection selection, Func<CancellationToken, Task> reauthorize,
        CancellationToken ct)
    {
        if (_selection is not null) throw new GroupRosterException(GroupRosterException.Unavailable);
        _selection = selection;
        await ValidateAsync(selection, ct);
        _reauthorize = reauthorize;
    }

    internal async Task CommitAsync(CancellationToken ct, IReadOnlyCollection<ParticipantContact>? contacts = null)
    {
        var saveStarted = false;
        var commitStarted = false;
        try
        {
            if (_selection is not { } selection || _reauthorize is not { } reauthorize)
                throw new GroupRosterException(GroupRosterException.Unavailable);
            _reauthorize = null;
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
            {
                // A failed save can already have discarded domain events. Only a read may
                // be retried, always against a fresh snapshot and never after COMMIT.
                if (saveStarted) throw new InvalidOperationException("The roster write cannot be repeated.");
                // Grants and settings can change during retry backoff. Refresh both on
                // each attempt while no database transaction is open.
                await reauthorize(token);
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
                var expiresAt = await ValidateAsync(selection, token);
                saveStarted = true;
                var shared = RosterValidation.ConfirmedMailboxes(selection.Resolutions);
                await MailboxReviewService.WriteRosterAsync(db, clock.GetUtcNow().UtcDateTime, token, contacts, shared);
                // A slow save can cross the expiry boundary even while versions are locked.
                EnsureActive(expiresAt);
                commitStarted = true;
                await tx.CommitAsync(token);
            }, ct);
        }
        catch (Exception ex)
        {
            // Nothing from a refused or uncertain batch may be flushed by a later save.
            db.ChangeTracker.Clear();
            if (ct.IsCancellationRequested || ex is OperationCanceledException) throw;
            if (commitStarted)
                throw new InvalidOperationException("The roster write could not be confirmed.");
            if (ex is GroupRosterException) throw;
            throw new GroupRosterException(GroupRosterException.Unavailable);
        }
    }

    private async Task<DateTime> ValidateAsync(GroupRosterSelection selection, CancellationToken ct)
    {
        var bindings = selection.Bindings;
        if (bindings.Length is < 1 or > RosterValidation.Limit)
            throw new GroupRosterException(GroupRosterException.Stale);

        // Only identifiers and revisions establish provenance. Staff may have corrected
        // the detached contact, and more than one person may use the same mailbox.
        var ids = bindings.Select(b => b.Member.Id).Order().ToArray();
        var rows = await (from member in db.ParticipantGroupMembers.AsNoTracking()
                          join groupRow in db.ParticipantGroups.AsNoTracking() on member.GroupId equals groupRow.Id
                          where groupRow.RetiredAtUtc == null && ids.Contains(member.Id)
                          orderby groupRow.Id, member.Id
                          select new
                          {
                              member.Id, member.GroupId, member.Version, member.ExpiresAtUtc,
                              GroupVersion = groupRow.Version
                          }).ToDictionaryAsync(row => row.Id, ct);
        if (rows.Count != bindings.Length || bindings.Any(binding =>
                !rows.TryGetValue(binding.Member.Id, out var row) || row.GroupId != binding.Group.Id ||
                row.GroupVersion != binding.Group.Version || row.Version != binding.Member.Version))
            throw new GroupRosterException(GroupRosterException.Stale);

        var expiresAt = rows.Values.Min(row => row.ExpiresAtUtc);
        EnsureActive(expiresAt);
        return expiresAt;
    }

    private void EnsureActive(DateTime expiresAt)
    {
        if (expiresAt <= clock.GetUtcNow().UtcDateTime)
            throw new GroupRosterException(GroupRosterException.Stale);
    }
}
