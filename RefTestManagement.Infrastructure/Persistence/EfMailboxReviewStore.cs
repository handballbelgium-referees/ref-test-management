using System.Data;
using System.Text;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Privacy;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.Security;
using Handball.Belgium.RefTestManagement.Infrastructure.Queries;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Persistence;

/// <summary>Exact-address review on a fresh context. No source identity or evidence leaves this adapter.</summary>
public sealed class EfMailboxReviewStore(IDbContextFactory<RefTestManagementContext> factory) : IMailboxReviewStore
{
    private enum Source { Export, Challenge, Target }
    private sealed record Pending(Source Source, Guid Id, long Version, DateTime Received);
    private sealed record State(MailboxReviewRequirement? Requirement, Pending? Next, MailboxReviewReply Reply, string Revision);

    public async Task<(MailboxReviewReply Reply, string Revision)> PreviewAsync(
        string normalized, DateTime now, CancellationToken ct)
    {
        await using var coordinator = await factory.CreateDbContextAsync(ct);
        return await coordinator.Database.CreateExecutionStrategy().ExecuteAsync(ct, async token =>
        {
            await using var db = await factory.CreateDbContextAsync(token);
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
            var state = await ReadAsync(db, normalized, now, token);
            await tx.CommitAsync(token);
            return (state.Reply, state.Revision);
        });
    }

    public async Task<MailboxReviewReply> ApplyAsync(string normalized, MailboxReviewAction action, string revision,
        DateTime now, Func<CancellationToken, Task<bool>> reauthorize, CancellationToken ct)
    {
        await using var coordinator = await factory.CreateDbContextAsync(ct);
        var writing = false;
        try
        {
            return await coordinator.Database.CreateExecutionStrategy().ExecuteAsync(ct, async token =>
            {
                // A failed commit acknowledgement must not apply the next interruption on retry.
                if (writing) return new MailboxReviewReply([], ErrorCode: "REVIEW_UNAVAILABLE");
                await using var db = await factory.CreateDbContextAsync(token);
                await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
                var state = await ReadAsync(db, normalized, now, token);
                if (state.Revision != revision || !state.Reply.AvailableActions.Contains(action))
                    return new MailboxReviewReply([], ErrorCode: "INVALID_PREVIEW");

                writing = true;
                var requirement = state.Requirement;
                switch (action)
                {
                    case MailboxReviewAction.RecordDispute:
                        var decision = await MailboxReviewService.StageAsync(db, normalized, now, token, MailboxReviewReason.Dispute);
                        if (!decision.RequirementId.HasValue)
                            return new MailboxReviewReply([], ErrorCode: "INVALID_PREVIEW");
                        break;
                    case MailboxReviewAction.Retain when requirement is not null && requirement.Retain(now):
                        break;
                    case MailboxReviewAction.Acknowledge when requirement is not null && state.Next is not null:
                        if (!await AcknowledgeAsync(db, requirement.Id, state.Next, now, token))
                            return new MailboxReviewReply([], ErrorCode: "INVALID_PREVIEW");
                        requirement.RecordInterruptionHandled(now);
                        db.Entry(requirement).Property(r => r.Version).IsModified = true;
                        break;
                    case MailboxReviewAction.Clear when requirement is not null:
                        // Never let an old, unverified credential survive a private resolution.
                        await MailboxPrivacyCleanup.HoldAsync(db, normalized, requirement.Id, now, token);
                        requirement.Clear(now);
                        db.MailboxReviewRequirements.Remove(requirement);
                        break;
                    default:
                        return new MailboxReviewReply([], ErrorCode: "INVALID_PREVIEW");
                }

                if (!await reauthorize(token)) return new MailboxReviewReply([], ErrorCode: "FORBIDDEN");
                await db.SaveChangesAsync(token);
                if (action == MailboxReviewAction.Acknowledge)
                {
                    await MailboxReviewService.RemoveOrphanAsync(db, normalized, now, token);
                    if (db.ChangeTracker.HasChanges()) await db.SaveChangesAsync(token);
                }
                await tx.CommitAsync(token);
                return new MailboxReviewReply([]);
            });
        }
        catch (DbUpdateConcurrencyException)
        {
            return new([], ErrorCode: "INVALID_PREVIEW");
        }
    }

    private static async Task<State> ReadAsync(RefTestManagementContext db, string normalized, DateTime now, CancellationToken ct)
    {
        var key = TokenService.HashBytes(normalized);
        var facts = await MailboxReviewService.InspectAsync(db, normalized, ct);
        var requirement = await db.MailboxReviewRequirements.SingleOrDefaultAsync(r => r.EmailLookupKey == key, ct);
        var actions = new List<MailboxReviewAction>();
        var revision = new StringBuilder();
        var pendingDelivery = await MailboxPrivacyCleanup.HasPendingExportAsync(db, normalized, ct);
        if (requirement?.Reason != MailboxReviewReason.Dispute && (facts.HasRecords || pendingDelivery))
            actions.Add(MailboxReviewAction.RecordDispute);

        Pending? next = null;
        if (requirement is null)
        {
            // A dispute can be recorded and then cleared during the preview lifetime. Bind absent
            // previews to the last clearance sequence without retaining a history of mailbox keys.
            var cleared = await db.AuditEvents.Where(e => e.Type == "MailboxReviewCleared")
                .MaxAsync(e => (long?)e.SeqId, ct);
            revision.Append("absent:").Append(cleared ?? 0);
        }
        else
        {
            revision.Append(requirement.Id).Append(':').Append(requirement.Version);
            next = await NextAsync(db, requirement.Id, revision, ct);
            if ((facts.HasRecords || pendingDelivery || next is not null) && now.AddMonths(12) > requirement.ReviewDueAtUtc)
                actions.Add(MailboxReviewAction.Retain);
            if (next is not null) actions.Add(MailboxReviewAction.Acknowledge);
            else if (!facts.Conflict && !pendingDelivery) actions.Add(MailboxReviewAction.Clear);
        }

        // Bind to exact row revisions as well as the marker, even when the visible state is unchanged.
        foreach (var member in await ParticipantGroupPrivacyQueries.MatchesAsync(db, normalized, ct))
            revision.Append("|g").Append(member.Id).Append(':').Append(member.Version);
        var exams = PrivacyWithdrawalQueries.EligibleRefTests(db.RefTests).AsNoTracking()
            .Where(e => e.EmailLookupKey == key || e.EmailLookupKey == null).OrderBy(e => e.Id)
            .Select(e => new { e.Id, e.Version, e.Email });
        await foreach (var exam in exams.AsAsyncEnumerable().WithCancellation(ct))
            if (PrivacyWithdrawalChallenge.NormalizeEmail(exam.Email) == normalized)
                revision.Append("|e").Append(exam.Id).Append(':').Append(exam.Version);
        // A whole-mailbox confirmation may consume its challenge without changing any exam.
        // Include pending work so a reviewer cannot interrupt a request accepted after preview.
        var targets = from t in db.PrivacyWithdrawalBatchTargets.AsNoTracking()
                      join exam in PrivacyWithdrawalQueries.EligibleRefTests(db.RefTests) on t.RefTestId equals exam.Id
                      where t.CompletedAt == null && t.PrivatelyHandledAtUtc == null &&
                            t.Authority != PrivacyWithdrawalAuthority.SingleExam &&
                            (exam.EmailLookupKey == key || exam.EmailLookupKey == null)
                      orderby t.Id
                      select new { t.Id, t.Version, t.MailboxReviewRequirementId, exam.Email };
        await foreach (var target in targets.AsAsyncEnumerable().WithCancellation(ct))
        {
            if (PrivacyWithdrawalChallenge.NormalizeEmail(target.Email) != normalized) continue;
            revision.Append("|w").Append(target.Id).Append(':').Append(target.Version);
            if (target.MailboxReviewRequirementId is null) actions.Remove(MailboxReviewAction.Clear);
        }
        var retries = ExamSessionRetryCleanupQueries.ForMailbox(db.ExamSessionEntries, key)
            .OrderBy(e => e.Id).Select(e => new { e.Id, e.Version });
        await foreach (var entry in retries.AsAsyncEnumerable().WithCancellation(ct))
            revision.Append("|r").Append(entry.Id).Append(':').Append(entry.Version);
        var challengeHash = PrivacyWithdrawalChallenge.HashNormalizedEmail(normalized);
        var challenge = await db.PrivacyWithdrawalChallenges.AsNoTracking().Where(c => c.NormalizedEmailHash == challengeHash)
            .Select(c => new { c.Id, c.Version }).SingleOrDefaultAsync(ct);
        if (challenge is not null) revision.Append("|c").Append(challenge.Id).Append(':').Append(challenge.Version);
        var exports = db.PersonalDataExportRequests.AsNoTracking().Where(r => r.Email != "")
            .OrderBy(r => r.Id).Select(r => new { r.Id, r.Version, r.Email });
        await foreach (var request in exports.AsAsyncEnumerable().WithCancellation(ct))
            if (PrivacyWithdrawalChallenge.NormalizeEmail(request.Email) == normalized)
                revision.Append("|p").Append(request.Id).Append(':').Append(request.Version);

        MailboxInterruptionKind? kind = next is null ? null : next.Source == Source.Export
            ? MailboxInterruptionKind.Export : MailboxInterruptionKind.Withdrawal;
        var reply = new MailboxReviewReply([.. actions], requirement?.RaisedAtUtc, requirement?.ReviewDueAtUtc,
            kind, next is null ? null : DateTime.SpecifyKind(next.Received, DateTimeKind.Utc));
        return new(requirement, next, reply, TokenService.Hash(revision.ToString()));
    }

    private static async Task<Pending?> NextAsync(RefTestManagementContext db, Guid id, StringBuilder revision, CancellationToken ct)
    {
        Pending? next = null;
        void Observe(Pending item)
        {
            revision.Append('|').Append(item.Source).Append(item.Id).Append(':').Append(item.Version);
            if (next is null || item.Received < next.Received) next = item;
        }

        var exports = db.PersonalDataExportRequests.AsNoTracking().Where(r => r.MailboxReviewRequirementId == id)
            .OrderBy(r => r.Id).Select(r => new Pending(Source.Export, r.Id, r.Version, r.CreatedAt));
        await foreach (var item in exports.AsAsyncEnumerable().WithCancellation(ct)) Observe(item);
        var held = PrivacyWithdrawalChallenge.HeldLookup(id);
        var challenge = await db.PrivacyWithdrawalChallenges.AsNoTracking().Where(c => c.NormalizedEmailHash == held)
            .Select(c => new Pending(Source.Challenge, c.Id, c.Version, c.CreatedAt)).SingleOrDefaultAsync(ct);
        if (challenge is not null) Observe(challenge);
        var targets = from t in db.PrivacyWithdrawalBatchTargets.AsNoTracking()
                      join batch in db.PrivacyWithdrawalBatches on t.BatchId equals batch.Id
                      where t.MailboxReviewRequirementId == id
                      orderby t.Id
                      select new Pending(Source.Target, t.Id, t.Version, batch.CreatedAt);
        await foreach (var item in targets.AsAsyncEnumerable().WithCancellation(ct)) Observe(item);
        return next;
    }

    private static async Task<bool> AcknowledgeAsync(RefTestManagementContext db, Guid id, Pending next,
        DateTime now, CancellationToken ct) => next.Source switch
    {
        Source.Export => (await db.PersonalDataExportRequests.SingleAsync(r => r.Id == next.Id &&
            r.MailboxReviewRequirementId == id && r.Version == next.Version, ct)).MarkPrivatelyHandled(now),
        Source.Challenge => (await db.PrivacyWithdrawalChallenges.SingleAsync(c => c.Id == next.Id &&
            c.Version == next.Version, ct)).MarkPrivatelyHandled(id),
        Source.Target => (await db.PrivacyWithdrawalBatchTargets.SingleAsync(t => t.Id == next.Id &&
            t.MailboxReviewRequirementId == id && t.Version == next.Version, ct)).MarkPrivatelyHandled(now),
        _ => false
    };
}
