using Handball.Belgium.RefTestManagement.Domain.ParticipantGroups;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.Security;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Queries;

/// <summary>Privacy rights include physically retained rows even after the staff selection cutoff.</summary>
public static class ParticipantGroupPrivacyQueries
{
    public static async Task<List<ParticipantGroupMember>> MatchesAsync(
        RefTestManagementContext db, string normalizedEmail, CancellationToken ct)
    {
        var key = TokenService.HashBytes(normalizedEmail);
        const int pageSize = 100;
        var matches = new List<ParticipantGroupMember>();
        var query = db.ParticipantGroupMembers.AsNoTracking().Where(m => m.EmailLookupKey == key);
        Guid? last = null;
        while (true)
        {
            var page = await (last is null ? query : query.Where(m => m.Id.CompareTo(last.Value) > 0))
                .OrderBy(m => m.Id).Take(pageSize).ToListAsync(ct);
            matches.AddRange(page.Where(m => PrivacyWithdrawalChallenge.NormalizeEmail(m.Email) == normalizedEmail));
            if (page.Count < pageSize) return matches;
            last = page[^1].Id;
        }
    }

    /// <summary>
    /// Mailbox control alone cannot establish which person is making a request.
    /// Compare only exact mailbox matches, using the same name rules as roster review.
    /// </summary>
    public static async Task<bool> RequiresStaffReviewAsync(RefTestManagementContext db, string normalizedEmail,
        IReadOnlyList<ParticipantGroupMember> matches, CancellationToken ct, IEnumerable<string>? priorNames = null) =>
        (await InspectMailboxAsync(db, normalizedEmail, matches, ct, priorNames)).Review;

    internal static async Task<(string? Address, bool Review)> InspectMailboxAsync(RefTestManagementContext db,
        string normalizedEmail, IReadOnlyList<ParticipantGroupMember> matches, CancellationToken ct,
        IEnumerable<string>? priorNames = null)
    {
        var address = matches.FirstOrDefault()?.Email;
        var names = matches.Select(m => m.Contact.NameKey).ToHashSet(StringComparer.Ordinal);
        if (priorNames is not null) names.UnionWith(priorNames);
        if (names.Count > 1) return (null, true);
        var key = TokenService.HashBytes(normalizedEmail);
        var exams = PrivacyWithdrawalQueries.EligibleRefTests(db.RefTests).AsNoTracking()
            .Where(t => t.EmailLookupKey == key || t.EmailLookupKey == null)
            .Select(t => new { t.Email, t.FirstName, t.LastName });
        await foreach (var exam in exams.AsAsyncEnumerable().WithCancellation(ct))
        {
            if (PrivacyWithdrawalChallenge.NormalizeEmail(exam.Email) != normalizedEmail) continue;
            try
            {
                address ??= exam.Email;
                names.Add(ParticipantContact.Create(exam.FirstName, exam.LastName, exam.Email).NameKey);
            }
            catch (ParticipantGroupException)
            {
                // Incomplete legacy details cannot establish an unambiguous identity.
                return (null, true);
            }
            if (names.Count > 1) return (null, true);
        }
        return (address, false);
    }

    /// <summary>Stage erasure on the verified challenge transaction. The caller saves and attributes the audit.</summary>
    public static async Task<Guid[]> WithdrawAsync(RefTestManagementContext db, string normalizedEmail,
        DateTime now, CancellationToken ct, List<ParticipantGroupMember>? matches = null)
    {
        matches ??= await MatchesAsync(db, normalizedEmail, ct);
        if (matches.Count == 0) return [];
        var counts = matches.CountBy(m => m.GroupId).ToDictionary();
        var ids = counts.Keys.Order().ToArray();
        // Keep the command bounded and load only this mailbox into each tracked aggregate.
        var key = TokenService.HashBytes(normalizedEmail);
        foreach (var page in ids.Chunk(100))
        {
            var groups = await db.ParticipantGroups.Where(g => page.Contains(g.Id))
                .OrderBy(g => g.Id).Include(g => g.Members.Where(m => m.EmailLookupKey == key))
                .ToListAsync(ct);
            var removed = groups.Sum(group => group.Withdraw(normalizedEmail, now));
            if (removed != page.Sum(id => counts[id])) throw new DbUpdateConcurrencyException();
        }
        await MailboxPrivacyCleanup.ClearExportsAsync(db, [normalizedEmail], now, ct);
        return ids;
    }
}
