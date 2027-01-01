using System.Data;
using Handball.Belgium.RefTestManagement.Application.Privacy;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.Security;
using Handball.Belgium.RefTestManagement.Infrastructure.Queries;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Storage;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Services;

/// <summary>
/// Stage a decision on the caller's serializable snapshot. The caller saves and commits even when
/// the outcome rules out the requested action. Inspecting a mailbox alone never changes its deadline.
/// </summary>
internal static class MailboxReviewService
{
    internal static Task<MailboxReviewDecision> InspectAsync(RefTestManagementContext db, string email, CancellationToken ct) =>
        MailboxReviewQueries.ReadAsync(db, PrivacyWithdrawalChallenge.NormalizeEmail(email), ct);

    internal static async Task<MailboxReviewDecision> StageAsync(RefTestManagementContext db, string email,
        DateTime now, CancellationToken ct, MailboxReviewReason? reason = null, IEnumerable<string>? priorNames = null)
    {
        RequireTransaction(db);
        var normalized = PrivacyWithdrawalChallenge.NormalizeEmail(email);
        var facts = await MailboxReviewQueries.ReadAsync(db, normalized, ct, priorNames);
        if (facts.Conflict) reason ??= MailboxReviewReason.ConflictingRecords;
        var key = TokenService.HashBytes(normalized);
        var requirement = db.MailboxReviewRequirements.Local
            .SingleOrDefault(r => r.EmailLookupKey.AsSpan().SequenceEqual(key));
        if (requirement is null && reason is null && facts.RequirementId is null) return facts;
        if (requirement is null && facts.RequirementId is Guid id)
            requirement = await db.MailboxReviewRequirements.SingleAsync(r => r.Id == id, ct);
        if (requirement is null)
        {
            // No directory of arbitrary addresses, including addresses entered by a reviewer.
            if (!facts.HasRecords && !await MailboxPrivacyCleanup.HasPendingExportAsync(db, normalized, ct))
                return facts;
            requirement = MailboxReviewRequirement.Raise(key, reason!.Value, now);
            db.MailboxReviewRequirements.Add(requirement);
            if (reason != MailboxReviewReason.Dispute) AttributeSystemEvent(db, requirement);
        }
        else if (reason.HasValue)
        {
            var escalated = requirement.Observe(reason.Value, now);
            if (escalated && reason != MailboxReviewReason.Dispute) AttributeSystemEvent(db, requirement);
        }

        await MailboxPrivacyCleanup.HoldAsync(db, normalized, requirement.Id, now, ct);
        await MailboxReviewQueries.HoldTargetsAsync(db, normalized, requirement.Id, now, ct);
        return facts with { RequirementId = requirement.Id };
    }

    /// <summary>Reinspect after source changes have been flushed, while the same transaction still owns them.</summary>
    internal static async Task RemoveOrphanAsync(RefTestManagementContext db, string email, DateTime now,
        CancellationToken ct)
    {
        RequireTransaction(db);
        var key = TokenService.HashBytes(PrivacyWithdrawalChallenge.NormalizeEmail(email));
        await MailboxReviewMaintenance.RemoveOrphanAsync(db, key, now, ct);
    }

    internal static async Task<bool> RemoveIfEmptyAsync(RefTestManagementContext db,
        MailboxReviewRequirement requirement, DateTime now, CancellationToken ct)
    {
        RequireTransaction(db);
        if (await MailboxReviewQueries.HasInterruptionsAsync(db, requirement.Id, ct) ||
            await MailboxReviewQueries.HasSourceAsync(db, requirement.EmailLookupKey, ct)) return false;
        requirement.Clear(now);
        AttributeSystemEvent(db, requirement);
        db.MailboxReviewRequirements.Remove(requirement);
        return true;
    }

    /// <summary>Recheck the exact challenge and source immediately before leaving the database for the provider.</summary>
    internal static async Task<bool> CanDispatchChallengeAsync(RefTestManagementContext db, string email,
        Func<CancellationToken, Task<bool>> stillEligible, Action retire, Job job, CancellationToken ct, bool withdrawal)
    {
        var claim = db.Entry(job).State == EntityState.Unchanged ? db.Entry(job).CurrentValues.Clone() : null;
        var staged = false;
        try
        {
            return await db.Database.CreateExecutionStrategy().ExecuteAsync(ct, async token =>
            {
                if (staged) throw new InvalidOperationException("Challenge eligibility could not be established.");
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
                if (!await stillEligible(token)) return false;
                var now = DateTime.UtcNow;
                var normalized = PrivacyWithdrawalChallenge.NormalizeEmail(email);
                staged = true;
                var decision = await StageAsync(db, normalized, now, token);
                if (decision.RequiresReview)
                {
                    if (db.ChangeTracker.HasChanges()) await db.SaveChangesAsync(token);
                    await tx.CommitAsync(token);
                    return false;
                }

                var eligible = decision.HasRecords;
                if (eligible && decision.HasRetry)
                {
                    var memberships = await ParticipantGroupPrivacyQueries.MatchesAsync(db, normalized, token);
                    var evidence = await ParticipantGroupPrivacyQueries.InspectRecordsAsync(db, normalized, memberships, token);
                    eligible = evidence.Address is not null || (withdrawal &&
                        await ExamSessionRetryCleanupQueries.ForMailbox(db.ExamSessionEntries, TokenService.HashBytes(normalized))
                            .AnyAsync(entry => entry.RetryExpiresAtUtc > now, token));
                }
                if (!await stillEligible(token)) return false;
                if (!eligible)
                {
                    // Retire only the reviewed version. A fresh record must not reactivate this link.
                    retire();
                    await db.SaveChangesAsync(token);
                }
                await tx.CommitAsync(token);
                return eligible;
            });
        }
        catch
        {
            // Keep the worker's own claim and its original concurrency token so the queue can
            // persist a bounded failure without overwriting a competing worker or a committed hold.
            db.ChangeTracker.Clear();
            if (claim is not null)
            {
                db.Entry(job).CurrentValues.SetValues(claim);
                db.Attach(job);
            }
            throw;
        }
    }

    /// <summary>A submitted roster may already have committed when its connection fails.</summary>
    internal static async Task SaveRosterAsync(RefTestManagementContext db, DateTime now, CancellationToken ct,
        IReadOnlyCollection<ParticipantContact>? contacts = null)
    {
        var started = false;
        try
        {
            await db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
            {
                if (started) throw new InvalidOperationException("The roster write cannot be repeated.");
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
                started = true;
                await WriteRosterAsync(db, now, token, contacts);
                await tx.CommitAsync(token);
            }, ct);
        }
        catch
        {
            db.ChangeTracker.Clear();
            throw;
        }
    }

    /// <summary>
    /// Include submitted identities before failed slots lose them. Reviewed sharing applies only to
    /// accepted rosters. Both rows of a reviewed pair may fail while an earlier source remains.
    /// </summary>
    internal static async Task WriteRosterAsync(RefTestManagementContext db, DateTime now, CancellationToken ct,
        IReadOnlyCollection<ParticipantContact>? contacts, IReadOnlySet<string>? confirmed = null)
    {
        RequireTransaction(db);
        var submitted = (contacts ?? []).ToLookup(c => c.MailboxKey, c => c.NameKey, StringComparer.Ordinal);
        var addresses = db.ChangeTracker.Entries<RefTest>().Where(e => e.State == EntityState.Added)
            .Select(e => PrivacyWithdrawalChallenge.NormalizeEmail(e.Entity.Email))
            .Concat(submitted.Select(g => g.Key)).Concat(confirmed ?? Enumerable.Empty<string>())
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        foreach (var address in addresses)
            await StageAsync(db, address, now, ct);
        await db.SaveChangesAsync(ct);
        foreach (var address in addresses)
            await StageAsync(db, address, now, ct,
                confirmed?.Contains(address) == true ? MailboxReviewReason.ConfirmedSharing : null, submitted[address]);
        if (db.ChangeTracker.HasChanges()) await db.SaveChangesAsync(ct);
    }

    /// <summary>Observe both sides of corrections separately. A corrected name is not a second person.</summary>
    internal static async Task SaveContactChangeAsync(RefTestManagementContext db, IEnumerable<string> emails,
        DateTime now, CancellationToken ct, string? confirmed = null)
    {
        RequireTransaction(db);
        var addresses = emails.Select(PrivacyWithdrawalChallenge.NormalizeEmail)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        foreach (var address in addresses)
            await StageAsync(db, address, now, ct);
        await db.SaveChangesAsync(ct);
        foreach (var address in addresses)
        {
            var decision = await StageAsync(db, address, now, ct,
                address == confirmed ? MailboxReviewReason.ConfirmedSharing : null);
            if (decision.RequirementId.HasValue && !decision.HasRecords)
                await RemoveOrphanAsync(db, address, now, ct);
        }
        if (db.ChangeTracker.HasChanges()) await db.SaveChangesAsync(ct);
    }

    // Discovery and orphan removal are automatic even in a browser with an authenticated cookie.
    // Scope the attribution to this exact typed event, leaving staff decisions and the source audit intact.
    private static void AttributeSystemEvent(RefTestManagementContext db, MailboxReviewRequirement requirement)
    {
        var stream = requirement.Id.ToString();
        var action = requirement.DomainEvents[^1].ActionName;
        db.ChangeTracker.Tracked += OnTracked;
        void OnTracked(object? sender, EntityTrackedEventArgs args)
        {
            if (args.Entry is not { State: EntityState.Added, Entity: AuditEvent e } ||
                e.StreamId != stream || e.Type != action) return;
            db.ChangeTracker.Tracked -= OnTracked;
            args.Entry.Property(nameof(AuditEvent.ActorName)).CurrentValue = "System";
            args.Entry.Property(nameof(AuditEvent.ActorEmail)).CurrentValue = string.Empty;
        }
    }

    private static void RequireTransaction(RefTestManagementContext db)
    {
        if (db.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != IsolationLevel.Serializable)
            throw new InvalidOperationException("Mailbox review requires a serializable transaction.");
    }
}
