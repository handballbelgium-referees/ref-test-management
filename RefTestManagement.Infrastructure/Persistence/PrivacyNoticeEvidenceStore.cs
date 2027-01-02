using System.Data.Common;
using Handball.Belgium.RefTestManagement.Application.Privacy;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Privacy;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Persistence;

/// <summary>Stage proof and the attempt event together. The caller owns the guarded save.</summary>
public static class PrivacyNoticeEvidenceStore
{
    private static IQueryable<RefTestNoticeEvidence> Pending(RefTestManagementContext db, Guid id) =>
        db.RefTestNoticeEvidence.Where(e => e.RefTestId == id && e.Purpose == NoticePurpose.Confirmation &&
            e.StartedAtUtc == null && e.OfferedRevision != null);

    public static async Task<PrivacyNoticeRead> CurrentAsync(RefTestManagementContext db, TimeProvider clock,
        CancellationToken ct)
    {
        try
        {
            return await PrivacyNoticeArchive.LoadAsync(db, null, ct, clock)
                ?? throw new PrivacyNoticeUnavailableException();
        }
        catch (DbException)
        {
            throw new PrivacyNoticeUnavailableException();
        }
    }

    /// <summary>Return the original confirmation for retries. Acknowledgements never yield a start receipt.</summary>
    public static async Task<Guid?> StageAsync(RefTestManagementContext db, RefTest attempt,
        PrivacyNoticeChoice choice, TimeProvider clock, CancellationToken ct)
    {
        attempt.EnsureParticipantAccess();
        var publication = await CurrentAsync(db, clock, ct);
        var current = publication.Current;
        PrivacyNoticeDecision.CheckOffer(attempt, choice, current);

        if (choice.Purpose == NoticePurpose.Acknowledgement)
        {
            if (attempt.Status is not (RefTestStatus.InProgress or RefTestStatus.Completed))
                throw new PrivacyNoticeChangedException();

            // There is no trustworthy edition anchor on a pre-archive legacy start.
            var anchor = await (from proof in db.RefTestNoticeEvidence
                                join edition in db.PrivacyNoticeEditions on proof.EditionId equals edition.Id
                                where proof.RefTestId == attempt.Id && proof.StartedAtUtc != null &&
                                      proof.Purpose == NoticePurpose.Confirmation
                                orderby proof.OfferedRevision descending
                                select new { proof.AcceptedAtUtc, proof.StartedAtUtc, edition.EffectiveAtUtc, edition.NoticeVersion })
                .FirstOrDefaultAsync(ct);
            if (anchor == null || anchor.AcceptedAtUtc != attempt.PrivacyNoticeAcceptedAt ||
                anchor.StartedAtUtc != attempt.StartedAt || anchor.NoticeVersion != attempt.PrivacyNoticeVersion ||
                anchor.EffectiveAtUtc >= current.EffectiveAtUtc)
                throw new PrivacyNoticeChangedException();

            if (await db.RefTestNoticeEvidence.AnyAsync(e => e.RefTestId == attempt.Id &&
                e.Purpose == NoticePurpose.Acknowledgement && e.EditionId == current.Id &&
                e.Language == choice.Language, ct))
                return null;
        }
        else
        {
            if (attempt.Status != RefTestStatus.Pending)
                throw new PrivacyNoticeChangedException();

            var previous = await Pending(db, attempt.Id).AsNoTracking()
                .OrderByDescending(e => e.OfferedRevision).FirstOrDefaultAsync(ct);
            if (PrivacyNoticeDecision.CanReuse(attempt, choice, previous, current))
                return previous!.Id;
        }

        if (choice.OfferedRevision != attempt.Version)
            throw new PrivacyNoticeChangedException();

        // The compatibility columns on older providers have microsecond precision.
        var instant = publication.NowUtc;
        var accepted = instant.AddTicks(-(instant.Ticks % TimeSpan.TicksPerMicrosecond));
        var evidence = RefTestNoticeEvidence.Record(attempt.Id, current.Id, choice.Language,
            choice.Purpose, choice.OfferedRevision, accepted);
        if (choice.Purpose == NoticePurpose.Confirmation)
            attempt.AcceptPrivacyNotice(current.NoticeVersion, accepted, choice.Language);
        else
            attempt.AcknowledgePrivacyNotice(current.NoticeVersion, choice.Language, accepted);

        // Acknowledgements and two choices at the same instant can leave the other
        // scalar fields unchanged. Both audit and concurrency interceptors must see the write.
        db.Entry(attempt).Property(t => t.Version).IsModified = true;
        db.RefTestNoticeEvidence.Add(evidence);
        return choice.Purpose == NoticePurpose.Confirmation ? evidence.Id : null;
    }

    /// <summary>Re-read the database clock after obtaining the write locks but before commit.</summary>
    internal static async Task CheckWinnerAsync(RefTestManagementContext db, Guid editionId,
        TimeProvider clock, Action validateAccess, CancellationToken ct)
    {
        PrivacyNoticeRead winner;
        try
        {
            winner = await CurrentAsync(db, clock, ct);
        }
        catch (PrivacyNoticeUnavailableException)
        {
            validateAccess();
            throw;
        }

        // Expiry and invalid credentials take precedence even when the publication changed
        // during the very same lock wait.
        validateAccess();
        if (winner.Current.Id != editionId)
            throw new PrivacyNoticeChangedException();
    }

    internal static async Task DiscardUnusedAsync(RefTestManagementContext db, Guid attemptId,
        Guid? winner, CancellationToken ct)
    {
        var unused = await Pending(db, attemptId).Where(e => e.Id != winner).ToArrayAsync(ct);
        db.RefTestNoticeEvidence.RemoveRange(unused);
    }

    public static async Task<RefTestNoticeEvidence> RequirePendingAsync(RefTestManagementContext db,
        RefTest attempt, TimeProvider clock, CancellationToken ct)
    {
        var proof = await Pending(db, attempt.Id).OrderByDescending(e => e.OfferedRevision).FirstOrDefaultAsync(ct);
        var publication = await CurrentAsync(db, clock, ct);
        if (!PrivacyNoticeDecision.IsCurrent(attempt, proof, publication.Current))
            throw new PrivacyNoticeChangedException();
        return proof!;
    }
}
