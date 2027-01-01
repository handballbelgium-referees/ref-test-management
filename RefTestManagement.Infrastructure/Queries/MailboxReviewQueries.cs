using Handball.Belgium.RefTestManagement.Application.Privacy;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.Security;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Queries;

/// <summary>Only examine the requested mailbox. The lookup key narrows, but never authorizes, a match.</summary>
internal static class MailboxReviewQueries
{
    internal static async Task<MailboxReviewDecision> ReadAsync(RefTestManagementContext db, string normalized,
        CancellationToken ct, IEnumerable<string>? priorNames = null)
    {
        var key = TokenService.HashBytes(normalized);
        var requirement = await db.MailboxReviewRequirements.AsNoTracking()
            .Where(r => r.EmailLookupKey == key).Select(r => (Guid?)r.Id).SingleOrDefaultAsync(ct);
        var groups = await ParticipantGroupPrivacyQueries.MatchesAsync(db, normalized, ct);
        var evidence = await ParticipantGroupPrivacyQueries.InspectRecordsAsync(db, normalized, groups, ct, priorNames);
        // Keep physically retained retry rows in scope until swept. Issuance still requires an active deadline.
        var retry = await ExamSessionRetryCleanupQueries.ForMailbox(db.ExamSessionEntries, key).AnyAsync(ct);
        return new(evidence.Address is not null || retry, retry, evidence.Conflict, requirement);
    }

    internal static async Task HoldTargetsAsync(RefTestManagementContext db, string normalized, Guid requirementId,
        DateTime now, CancellationToken ct)
    {
        var key = TokenService.HashBytes(normalized);
        var query = from t in db.PrivacyWithdrawalBatchTargets
                    join exam in PrivacyWithdrawalQueries.EligibleRefTests(db.RefTests) on t.RefTestId equals exam.Id
                    where t.Authority != PrivacyWithdrawalAuthority.SingleExam && t.CompletedAt == null
                        && t.PrivatelyHandledAtUtc == null && t.HeldAtUtc == null
                        && (exam.EmailLookupKey == key || exam.EmailLookupKey == null)
                    orderby t.Id
                    select new { Target = t, exam.Email };
        await foreach (var row in query.AsAsyncEnumerable().WithCancellation(ct))
        {
            if (PrivacyWithdrawalChallenge.NormalizeEmail(row.Email) == normalized)
                row.Target.HoldForReview(requirementId, now);
        }
    }

    internal static async Task<bool> HasInterruptionsAsync(RefTestManagementContext db, Guid id, CancellationToken ct) =>
        await db.PersonalDataExportRequests.AnyAsync(r => r.MailboxReviewRequirementId == id, ct) ||
        await db.PrivacyWithdrawalBatchTargets.AnyAsync(t => t.MailboxReviewRequirementId == id, ct) ||
        await db.PrivacyWithdrawalChallenges.AnyAsync(c =>
            c.NormalizedEmailHash == PrivacyWithdrawalChallenge.HeldLookup(id), ct);

    /// <summary>
    /// A retry or a daily sweep may have only the lookup key. Never reverse it or retain the
    /// address. Compare legacy rows using the same application normalization as a new request.
    /// </summary>
    internal static async Task<bool> HasSourceAsync(RefTestManagementContext db, byte[] key, CancellationToken ct)
    {
        if (await ExamSessionRetryCleanupQueries.ForMailbox(db.ExamSessionEntries, key).AnyAsync(ct))
            return true;

        var hash = Convert.ToHexString(key);
        if (await db.PrivacyWithdrawalChallenges.AnyAsync(c =>
                c.NormalizedEmailHash == hash && c.Email != "", ct)) return true;

        var exams = PrivacyWithdrawalQueries.EligibleRefTests(db.RefTests);
        return await ContainsAsync(exams.Where(t => t.EmailLookupKey == key || t.EmailLookupKey == null)
                   .Select(t => t.Email)) ||
               await ContainsAsync(db.ParticipantGroupMembers.Where(m => m.EmailLookupKey == key)
                   .Select(m => m.Email)) ||
               await ContainsAsync(db.PersonalDataExportRequests.Where(r => r.Email != "").Select(r => r.Email));

        async Task<bool> ContainsAsync(IQueryable<string> query)
        {
            await foreach (var address in query.AsAsyncEnumerable().WithCancellation(ct))
                if (TokenService.HashBytes(PrivacyWithdrawalChallenge.NormalizeEmail(address)).AsSpan().SequenceEqual(key))
                    return true;
            return false;
        }
    }
}
