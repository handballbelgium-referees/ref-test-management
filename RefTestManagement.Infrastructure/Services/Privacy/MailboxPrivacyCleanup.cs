using System.Data;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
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

    /// <summary>
    /// An address change invalidates both mailboxes' pending challenges. A verified obligation
    /// must be resolved separately, even if its delivery is leased or its retries are exhausted.
    /// </summary>
    internal static async Task BeforeCorrectionAsync(RefTestManagementContext context, Guid attemptId,
        string oldEmail, string newEmail, DateTime nowUtc, CancellationToken ct)
    {
        if (context.Database.CurrentTransaction?.GetDbTransaction().IsolationLevel != IsolationLevel.Serializable)
            throw new InvalidOperationException("Recipient correction requires a serializable transaction.");

        var addresses = new HashSet<string>(StringComparer.Ordinal)
        {
            PrivacyWithdrawalChallenge.NormalizeEmail(oldEmail),
            PrivacyWithdrawalChallenge.NormalizeEmail(newEmail)
        };
        if (addresses.Count == 1) return;

        // A batch can be terminal while individual exhausted targets still need review.
        if (await context.PrivacyWithdrawalBatchTargets.AnyAsync(
                t => t.RefTestId == attemptId && t.CompletedAt == null, ct))
            throw new RecipientCorrectionException(RecipientCorrectionException.Review);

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

    private static async Task<List<PersonalDataExportRequest>> MatchingExportsAsync(
        RefTestManagementContext context, IEnumerable<string> addresses, CancellationToken ct)
    {
        // Request addresses have no indexed normalized key. Compare in managed code so e.g.
        // an accent-insensitive collation cannot erase a different mailbox's pending request.
        var keys = addresses.ToHashSet(StringComparer.Ordinal);
        var ids = new List<Guid>();
        await foreach (var row in context.PersonalDataExportRequests.AsNoTracking()
            .Where(r => r.Email != string.Empty).OrderBy(r => r.Id).Select(r => new { r.Id, r.Email })
            .AsAsyncEnumerable().WithCancellation(ct))
        {
            if (keys.Contains(PrivacyWithdrawalChallenge.NormalizeEmail(row.Email))) ids.Add(row.Id);
        }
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
