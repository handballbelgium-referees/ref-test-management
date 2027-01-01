using System.Data;
using System.Security.Cryptography;
using System.Text;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Jobs;

/// <summary>
/// Binds a claimed optional mail job to its original destinations. The provider call runs outside
/// the reservation transaction. A lost acknowledgement must never become permission to resend.
/// </summary>
public sealed class MailDispatchReceiptStore(
    IDbContextFactory<RefTestManagementContext> factory,
    IDataProtectionProvider protection,
    TimeProvider? timeProvider = null)
{
    private DateTime Now => (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;

    private static string RecipientSlot(byte[] key, string canonical) =>
        Convert.ToHexString(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(canonical)));

    /// <summary>A previous rejection is transferable only if its original recipient can be proven.</summary>
    internal static bool MatchesRecipient(IDataProtectionProvider protection, Job job, string slot, string address)
    {
        if (job.ProtectedRecipientKey == null) return false;
        try
        {
            var key = protection.CreateProtector("MailDispatchRecipient.v1", job.Id.ToString("N"))
                .Unprotect(Convert.FromBase64String(job.ProtectedRecipientKey));
            return key.Length == 32 && RecipientSlot(key, address.Trim().ToUpperInvariant()) == slot;
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return false;
        }
    }

    public async Task<bool> DispatchAsync(
        Job job,
        IReadOnlyCollection<string> recipients,
        Func<string, Func<CancellationToken, Task<bool>>, CancellationToken, Task<bool>> send,
        Func<string, CancellationToken, Task<bool>> eligible,
        CancellationToken ct,
        Func<RefTestManagementContext, CancellationToken, Task<bool>>? checkInvitation = null)
    {
        if (job.JobType is not (JobType.InvitationEmail or JobType.ApprovalNotificationEmail
            or JobType.ApprovalDecisionEmail or JobType.ReportEmail))
            throw new InvalidOperationException("This job does not use recipient slots.");

        await using var db = await factory.CreateDbContextAsync(ct);
        var claim = await CurrentClaim(db, job).AsNoTracking().SingleOrDefaultAsync(ct);
        if (claim is null)
            return Stop(job);

        var slots = await db.MailDispatchReceipts.AsNoTracking().Where(r => r.JobId == job.Id)
            .ToDictionaryAsync(r => r.Slot, ct);
        var wrapped = claim.ProtectedRecipientKey;
        if ((wrapped is null) != (slots.Count == 0)
            || slots.Values.Any(r => r.State is DispatchState.Reserved or DispatchState.Uncertain))
            return Reconcile(job);

        var protector = protection.CreateProtector("MailDispatchRecipient.v1", job.Id.ToString("N"));
        byte[] key;
        try
        {
            key = wrapped is null ? RandomNumberGenerator.GetBytes(32)
                : protector.Unprotect(Convert.FromBase64String(wrapped));
        }
        catch (Exception ex) when (ex is CryptographicException or FormatException)
        {
            return Reconcile(job);
        }

        var destinations = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var address in recipients)
        {
            var canonical = address.Trim().ToUpperInvariant();
            if (canonical.Length != 0)
                destinations.TryAdd(RecipientSlot(key, canonical), address.Trim());
        }
        if (wrapped is not null)
        {
            foreach (var removed in slots.Values.Where(r => r.State == DispatchState.Ready
                && !destinations.ContainsKey(r.Slot)))
                await TransitionAsync(db, job, removed.Slot, DispatchState.Ready, DispatchState.Retired, ct);
        }

        EmailException? rejection = null;
        var accepted = false;
        foreach (var (slot, address) in destinations)
        {
            if (wrapped is not null)
            {
                if (!slots.TryGetValue(slot, out var existing) || existing.State == DispatchState.Retired)
                    continue;
                if (existing.State == DispatchState.Accepted)
                {
                    accepted = true;
                    continue;
                }
            }

            var reserved = false;
            async Task<bool> ReserveAsync(CancellationToken token)
            {
                if (reserved || !await eligible(address, token))
                    return false;
                token.ThrowIfCancellationRequested();
                if (job.JobType == JobType.InvitationEmail)
                {
                    if (checkInvitation == null || destinations.Count != 1) return false;
                    reserved = await ReserveInvitationAsync(db, job, slot, wrapped,
                        wrapped ?? Convert.ToBase64String(protector.Protect(key)), checkInvitation, token);
                    return reserved;
                }
                if (wrapped is null)
                {
                    // Delay the freeze until the first eligible handoff.
                    wrapped = Convert.ToBase64String(protector.Protect(key));
                    foreach (var id in destinations.Keys)
                        slots.Add(id, MailDispatchReceipt.Create(job.Id, id, Now));
                    slots[slot].Transition(DispatchState.Reserved, Now);
                    await FreezeAsync(db, job, wrapped, slots.Values, token);
                }
                else
                    await TransitionAsync(db, job, slot, DispatchState.Ready, DispatchState.Reserved, token);
                reserved = true;
                return true;
            }

            bool delivered;
            try
            {
                delivered = await send(address, ReserveAsync, ct);
            }
            catch (EmailException ex) when (reserved && ex.ConfirmedRejection)
            {
                rejection = ex;
                delivered = false;
            }
            catch (Exception ex) when (reserved)
            {
                // Once the call could have reached the provider even a cancellation is ambiguous.
                await TransitionAsync(db, job, slot, DispatchState.Reserved, DispatchState.Uncertain,
                    CancellationToken.None);
                Reconcile(job);
                if (ex is OperationCanceledException)
                    throw;
                return false;
            }

            if (!reserved)
                return Stop(job);
            await TransitionAsync(db, job, slot, DispatchState.Reserved,
                delivered ? DispatchState.Accepted : DispatchState.Ready, CancellationToken.None);
            if (delivered)
                accepted = true;
            else
                rejection ??= new EmailException(address) { ConfirmedRejection = true };
        }

        if (rejection is not null)
            throw rejection;
        if (!accepted)
            job.RetireDelivery(JobDisposition.Obsolete, Now);
        return accepted;
    }

    private IQueryable<Job> CurrentClaim(RefTestManagementContext db, Job job)
    {
        var now = Now;
        return db.Jobs.Where(j => j.Id == job.Id && j.Version == job.Version && j.JobType == job.JobType
            && j.Status == JobStatus.Processing && j.LockedUntil > now);
    }

    // Both first handoff and confirmed-rejection retry serialize against retirement on the
    // live job row. A new context per retry prevents a failed freeze leaking into a replay.
    private Task<bool> ReserveInvitationAsync(RefTestManagementContext db, Job job, string slot,
        string? previous, string binding, Func<RefTestManagementContext, CancellationToken, Task<bool>> check,
        CancellationToken ct) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            await using var writer = await factory.CreateDbContextAsync(token);
            await using var tx = await writer.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
            if (!await check(writer, token)) return false;
            // Acquire the same write lock on a retry even though the frozen key stays unchanged.
            // A stale worker cannot revive a retired job, including after a claim or retry race.
            var bound = await CurrentClaim(writer, job).Where(j => j.ProtectedRecipientKey == previous)
                .ExecuteUpdateAsync(setters => setters.SetProperty(j => j.ProtectedRecipientKey, binding), token);
            if (bound != 1 || !await check(writer, token)) return false;
            if (previous == null)
            {
                var receipt = MailDispatchReceipt.Create(job.Id, slot, Now);
                receipt.Transition(DispatchState.Reserved, Now);
                writer.MailDispatchReceipts.Add(receipt);
                await writer.SaveChangesAsync(token);
            }
            else
                await TransitionAsync(writer, job, slot, DispatchState.Ready, DispatchState.Reserved, token);

            await tx.CommitAsync(token);
            return true;
        }, ct);

    private Task FreezeAsync(RefTestManagementContext db, Job job, string wrapped,
        IEnumerable<MailDispatchReceipt> slots, CancellationToken ct) =>
        db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
        {
            await using var writer = await factory.CreateDbContextAsync(token);
            await using var tx = await writer.Database.BeginTransactionAsync(token);
            // Preserve the claim version. Only a live owner can install this binding once.
            var bound = await CurrentClaim(writer, job).Where(j => j.ProtectedRecipientKey == null)
                .ExecuteUpdateAsync(setters => setters.SetProperty(j => j.ProtectedRecipientKey, wrapped), token);
            if (bound != 1)
                throw new DbUpdateConcurrencyException("Mail dispatch claim lost.");
            writer.MailDispatchReceipts.AddRange(slots);
            await writer.SaveChangesAsync(token);
            await tx.CommitAsync(token);
        }, ct);

    private async Task TransitionAsync(RefTestManagementContext db, Job job, string slot,
        DispatchState from, DispatchState to, CancellationToken ct)
    {
        var now = Now;
        var rows = db.MailDispatchReceipts.Where(r => r.JobId == job.Id && r.Slot == slot && r.State == from);
        // A late provider acknowledgement still belongs to the reserved slot, even if the
        // lease expired in flight. A new reservation always requires a current claim.
        if (from == DispatchState.Ready)
        {
            var claim = CurrentClaim(db, job);
            rows = rows.Where(_ => claim.Any());
        }
        var changed = await rows.ExecuteUpdateAsync(setters => setters
            .SetProperty(r => r.State, to).SetProperty(r => r.UpdatedAt, now)
            .SetProperty(r => r.Version, r => r.Version + 1), ct);
        if (changed != 1)
            throw new DbUpdateConcurrencyException("Mail dispatch slot unavailable.");
    }

    private bool Reconcile(Job job)
    {
        job.RetireDelivery(JobDisposition.ReconciliationRequired, Now);
        return false;
    }

    private static bool Stop(Job job)
    {
        if (job.Status == JobStatus.Processing)
            job.DeferUntil(job.ExecuteAfter);
        return false;
    }
}
