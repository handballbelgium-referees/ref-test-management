using System.Data;
using System.Runtime.CompilerServices;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.Security;
using Handball.Belgium.RefTestManagement.Infrastructure.Queries;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Services;

/// <summary>Staged inside the same transaction as the change. The caller owns SaveChanges and commit.</summary>
internal static class MailboxPrivacyCleanup
{
    private static readonly JsonSerializerOptions JobPayloadOptions = new(JsonSerializerDefaults.Web);
    private const string ErasureReason = "Participant personal data was erased";
    private const string CorrectionReason = "Participant contact corrected";
    private const string IneligibleReason = "Delivery no longer eligible";

    /// <summary>
    /// Retire the existing credentials and jobs in the caller's transaction. Only verified
    /// exports leave an interruption for the private reviewer. A later clearance cannot
    /// re-enable an earlier challenge or delivery.
    /// </summary>
    internal static async Task HoldAsync(RefTestManagementContext context, string normalizedEmail,
        Guid requirementId, DateTime nowUtc, CancellationToken ct)
    {
        var addresses = new HashSet<string>(StringComparer.Ordinal) { normalizedEmail };
        var requests = await MatchingExportsAsync(context, addresses, ct);
        foreach (var request in requests)
            if (request.HoldForReview(requirementId, nowUtc))
                await StageExportFollowUpAsync(context, request, ct);

        await ClearExportRequestsAsync(context, requests, nowUtc, IneligibleReason, ct);
        await ClearWithdrawalChallengesAsync(context, addresses, nowUtc, IneligibleReason, ct);
    }

    internal const string ExportFollowUp = "PersonalDataExportFollowUpRequired";

    /// <summary>Use the existing sanitized signal once, even when discovery precedes the delivery worker.</summary>
    internal static async Task<AuditEvent?> StageExportFollowUpAsync(RefTestManagementContext context,
        PersonalDataExportRequest request, CancellationToken ct)
    {
        var stream = request.Id.ToString();
        var history = context.AuditEvents.Where(e => e.StreamId == stream);
        if (context.AuditEvents.Local.Any(e => e.StreamId == stream && e.Type == ExportFollowUp) ||
            await history.AnyAsync(e => e.Type == ExportFollowUp, ct)) return null;

        // A valid confirmation or an uncertain-outcome event may be staged in this same save.
        // Leave the interceptor its next consecutive versions on this request's stream.
        var version = await history.MaxAsync(e => (long?)e.Version, ct) ?? 0;
        var flag = new AuditEvent
        {
            StreamId = stream,
            Version = version + request.DomainEvents.Count + 1,
            Type = ExportFollowUp,
            ActorName = "System",
            Data = """{"followUpRequired":true}"""
        };
        context.AuditEvents.Add(flag);
        return flag;
    }

    /// <summary>Only a verified commitment can independently justify keeping a requirement.</summary>
    internal static async Task<bool> HasPendingExportAsync(RefTestManagementContext context,
        string normalizedEmail, CancellationToken ct)
    {
        var addresses = new HashSet<string>(StringComparer.Ordinal) { normalizedEmail };
        await foreach (var _ in MatchingExportIdsAsync(context, addresses, ct, verifiedOnly: true))
            return true;
        return false;
    }

    /// <summary>
    /// An address change invalidates both mailboxes' pending challenges. A verified obligation
    /// must be resolved separately, even if its delivery is leased or its retries are exhausted.
    /// </summary>
    internal static async Task BeforeCorrectionAsync(RefTestManagementContext context, Guid attemptId,
        string oldEmail, string newEmail, DateTime nowUtc, CancellationToken ct)
    {
        if (context.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != IsolationLevel.Serializable)
            throw new InvalidOperationException("Recipient correction requires a serializable transaction.");

        var previous = PrivacyWithdrawalChallenge.NormalizeEmail(oldEmail);
        var proposed = PrivacyWithdrawalChallenge.NormalizeEmail(newEmail);
        if (previous == proposed) return;
        var addresses = new HashSet<string>(StringComparer.Ordinal) { previous, proposed };

        // A batch can be terminal while individual exhausted targets still need review.
        if (await context.PrivacyWithdrawalBatchTargets.AnyAsync(
                t => t.RefTestId == attemptId && t.CompletedAt == null && t.PrivatelyHandledAtUtc == null, ct))
            throw new RecipientCorrectionException(RecipientCorrectionException.Review);

        // A held export no longer has a recipient. Only its linked obligation blocks the
        // correction, not the mere existence of a review requirement on either mailbox.
        var previousKey = TokenService.HashBytes(previous);
        var proposedKey = TokenService.HashBytes(proposed);
        if (await context.MailboxReviewRequirements.AnyAsync(
                review => (review.EmailLookupKey == previousKey || review.EmailLookupKey == proposedKey)
                          && context.PersonalDataExportRequests.Any(request =>
                              request.MailboxReviewRequirementId == review.Id &&
                              request.VerifiedAt != null && request.PrivatelyHandledAtUtc == null), ct))
            throw new RecipientCorrectionException(RecipientCorrectionException.Review);

        var sourceReview = await context.MailboxReviewRequirements.AsNoTracking()
            .Where(r => r.EmailLookupKey == previousKey).Select(r => (Guid?)r.Id).SingleOrDefaultAsync(ct);
        if (sourceReview is Guid id)
        {
            var held = PrivacyWithdrawalChallenge.HeldLookup(id);
            if (await context.PrivacyWithdrawalChallenges.AnyAsync(c => c.NormalizedEmailHash == held, ct))
                throw new RecipientCorrectionException(RecipientCorrectionException.Review);
        }

        var requests = await MatchingExportsAsync(context, addresses, ct);
        if (requests.Any(r => r.VerifiedAt.HasValue))
            throw new RecipientCorrectionException(RecipientCorrectionException.Review);

        await ClearExportRequestsAsync(context, requests, nowUtc, CorrectionReason, ct);
        await ClearWithdrawalChallengesAsync(context, addresses, nowUtc, CorrectionReason, ct);
    }

    /// <summary>Remove stale deliveries without removing a mailbox's remaining withdrawal rights.</summary>
    internal static async Task AfterRemovalAsync(RefTestManagementContext context,
        IEnumerable<ParticipantContact> priorContacts, DateTime nowUtc, CancellationToken ct)
    {
        var prior = priorContacts.ToLookup(c => c.MailboxKey, c => c.NameKey, StringComparer.Ordinal);
        var addresses = prior.Select(g => g.Key).ToHashSet(StringComparer.Ordinal);
        if (addresses.Count == 0) return;
        await ClearExportsAsync(context, addresses, nowUtc, ct);
        foreach (var page in addresses.Chunk(100))
        {
            var hashes = page.Select(PrivacyWithdrawalChallenge.HashNormalizedEmail).ToArray();
            var challenges = await context.PrivacyWithdrawalChallenges
                .Where(c => hashes.Contains(c.NormalizedEmailHash) && c.Email != string.Empty)
                .ToListAsync(ct);
            foreach (var challenge in challenges)
            {
                var address = PrivacyWithdrawalChallenge.NormalizeEmail(challenge.Email);
                if (!addresses.Contains(address)) continue;
                var matches = await ParticipantGroupPrivacyQueries.MatchesAsync(context, address, ct);
                // An older challenge must not transfer to someone else when a shared
                // address becomes unambiguous again after a correction or removal.
                if (await ParticipantGroupPrivacyQueries.RequiresStaffReviewAsync(
                        context, address, matches, ct, prior[address]))
                {
                    await ClearWithdrawalAsync(context, address, nowUtc, ct);
                    continue;
                }
                if (matches.Count != 0) continue;
                var key = TokenService.HashBytes(address);
                if (await ExamSessionRetryCleanupQueries.ForMailbox(context.ExamSessionEntries, key)
                        .AnyAsync(entry => entry.RetryExpiresAtUtc > nowUtc, ct)) continue;
                var exams = await PrivacyWithdrawalQueries.EligibleRefTests(context.RefTests)
                    .Where(t => t.EmailLookupKey == key || t.EmailLookupKey == null)
                    .Select(t => t.Email).ToListAsync(ct);
                if (exams.Any(email => PrivacyWithdrawalChallenge.NormalizeEmail(email) == address)) continue;
                await ClearWithdrawalAsync(context, address, nowUtc, ct);
            }
        }
    }

    internal static async Task ClearExportsAsync(RefTestManagementContext context, IEnumerable<string> addresses,
        DateTime nowUtc, CancellationToken ct)
    {
        var requests = await MatchingExportsAsync(context, addresses, ct);
        await ClearExportRequestsAsync(context, requests, nowUtc, ErasureReason, ct);
    }

    private static async IAsyncEnumerable<Guid> MatchingExportIdsAsync(RefTestManagementContext context,
        HashSet<string> addresses, [EnumeratorCancellation] CancellationToken ct, bool verifiedOnly = false)
    {
        // Request addresses have no indexed normalized key. Compare in managed code so e.g.
        // an accent-insensitive collation cannot erase a different mailbox's pending request.
        await foreach (var row in context.PersonalDataExportRequests.AsNoTracking()
            .Where(r => r.Email != string.Empty && (!verifiedOnly || r.VerifiedAt != null))
            .OrderBy(r => r.Id).Select(r => new { r.Id, r.Email })
            .AsAsyncEnumerable().WithCancellation(ct))
        {
            if (addresses.Contains(PrivacyWithdrawalChallenge.NormalizeEmail(row.Email))) yield return row.Id;
        }
    }

    private static async Task<List<PersonalDataExportRequest>> MatchingExportsAsync(
        RefTestManagementContext context, IEnumerable<string> addresses, CancellationToken ct)
    {
        var keys = addresses.ToHashSet(StringComparer.Ordinal);
        var ids = new List<Guid>();
        await foreach (var id in MatchingExportIdsAsync(context, keys, ct)) ids.Add(id);
        var requests = new List<PersonalDataExportRequest>();
        foreach (var page in ids.Chunk(100))
            requests.AddRange(await context.PersonalDataExportRequests.Where(r => page.Contains(r.Id))
                .OrderBy(r => r.Id).ToListAsync(ct));
        return requests;
    }

    private static async Task ClearExportRequestsAsync(RefTestManagementContext context,
        List<PersonalDataExportRequest> requests, DateTime nowUtc, string reason, CancellationToken ct)
    {
        if (requests.Count == 0) return;
        // An export request covers all records for this mailbox. Erasing any one record
        // invalidates the pending snapshot so a delivery worker cannot send pre-erasure data.
        var requestIds = requests.Select(request => request.Id).ToHashSet();
        foreach (var request in requests)
            request.ClearForPrivacyErasure();

        // Both export jobs carry only the request ID. Cancel them as part of the same unit of
        // work so an erasure cannot leave a retryable challenge or data delivery behind.
        var exportJobs = await context.Jobs
            .Where(job => (job.JobType == JobType.PersonalDataExportChallengeEmail
                           || job.JobType == JobType.PersonalDataExportDeliveryEmail)
                          && (job.Status == JobStatus.Pending || job.Status == JobStatus.Processing))
            .OrderBy(job => job.Id).ToListAsync(ct);

        foreach (var job in exportJobs)
        {
            if (string.IsNullOrEmpty(job.Payload))
                continue;

            try
            {
                var requestId = job.JobType switch
                {
                    JobType.PersonalDataExportChallengeEmail =>
                        JsonSerializer.Deserialize<PersonalDataExportChallengeEmailPayload>(
                            job.Payload, JobPayloadOptions)?.RequestId,
                    JobType.PersonalDataExportDeliveryEmail =>
                        JsonSerializer.Deserialize<PersonalDataExportDeliveryEmailPayload>(
                            job.Payload, JobPayloadOptions)?.RequestId,
                    _ => null
                };
                if (requestId.HasValue && requestIds.Contains(requestId.Value))
                    job.Cancel(reason, nowUtc);
            }
            catch (JsonException)
            {
                // An unrelated malformed job must not prevent this erasure from completing.
            }
        }
    }

    internal static Task ClearWithdrawalAsync(RefTestManagementContext context, string normalizedEmail,
        DateTime nowUtc, CancellationToken ct) =>
        ClearWithdrawalChallengesAsync(context, new HashSet<string>(StringComparer.Ordinal) { normalizedEmail },
            nowUtc, ErasureReason, ct);

    private static async Task ClearWithdrawalChallengesAsync(RefTestManagementContext context,
        HashSet<string> addresses, DateTime nowUtc, string reason, CancellationToken ct)
    {
        var hashes = addresses.Select(PrivacyWithdrawalChallenge.HashNormalizedEmail).ToArray();
        var challenges = await context.PrivacyWithdrawalChallenges
            .Where(c => hashes.Contains(c.NormalizedEmailHash) && c.Email != string.Empty && c.VerifiedAt == null)
            .OrderBy(c => c.Id).ToListAsync(ct);
        challenges.RemoveAll(c => !addresses.Contains(PrivacyWithdrawalChallenge.NormalizeEmail(c.Email)));
        if (challenges.Count == 0)
            return;

        var challengeIds = challenges.Select(challenge => challenge.Id).ToHashSet();
        foreach (var challenge in challenges)
            challenge.ClearForPrivacyErasure();

        await CancelWithdrawalJobsAsync(context, challengeIds, nowUtc, reason, ct);
    }

    internal static Task CancelWithdrawalJobAsync(RefTestManagementContext context, Guid id, DateTime now, CancellationToken ct) =>
        CancelWithdrawalJobsAsync(context, [id], now, IneligibleReason, ct);

    private static async Task CancelWithdrawalJobsAsync(RefTestManagementContext context, HashSet<Guid> challengeIds,
        DateTime nowUtc, string reason, CancellationToken ct)
    {
        // Withdrawal challenge jobs carry only the challenge ID. A confirmed batch has already
        // cleared its address and is intentionally not selected here, so erasing its first target
        // cannot clear the remaining durable targets or cancel the batch job.
        var challengeJobs = await context.Jobs
            .Where(job => job.JobType == JobType.PrivacyWithdrawalChallengeEmail
                          && (job.Status == JobStatus.Pending || job.Status == JobStatus.Processing))
            .OrderBy(job => job.Id).ToListAsync(ct);

        foreach (var job in challengeJobs)
        {
            if (string.IsNullOrEmpty(job.Payload))
                continue;

            try
            {
                var challengeId = JsonSerializer
                    .Deserialize<PrivacyWithdrawalChallengeEmailPayload>(job.Payload, JobPayloadOptions)
                    ?.ChallengeId;
                if (challengeId.HasValue && challengeIds.Contains(challengeId.Value))
                    job.Cancel(reason, nowUtc);
            }
            catch (JsonException)
            {
                // An unrelated malformed job must not prevent this erasure from completing.
            }
        }
    }
}
