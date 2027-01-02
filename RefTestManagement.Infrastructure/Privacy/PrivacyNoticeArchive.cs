using System.Data;
using System.Data.Common;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Privacy;
using Handball.Belgium.RefTestManagement.Domain.Privacy;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Privacy;

public sealed record PrivacyNoticeRead(PrivacyNoticeEdition Edition, PrivacyNoticeEdition Current,
    PrivacyNoticePublication Content, DateTime NowUtc, DateTime RefreshAtUtc);

/// <summary>Only the offline operator command can append. Reads never fall back to appsettings.</summary>
public static class PrivacyNoticeArchive
{
    public static async Task<PrivacyNoticeRead?> LoadAsync(RefTestManagementContext db, Guid? revision,
        CancellationToken ct, TimeProvider? clock = null)
    {
        var now = await PrivacyNoticeClock.ReadAsync(db, ct, clock);
        var due = db.PrivacyNoticeEditions.AsNoTracking().Where(e => e.EffectiveAtUtc <= now);
        var current = await due.OrderByDescending(e => e.EffectiveAtUtc).FirstOrDefaultAsync(ct);
        if (current == null) return null;

        // A damaged UTC boundary must not silently keep yesterday's notice eligible.
        var today = DateOnly.FromDateTime(BrusselsTime.ToLocal(now).DateTime);
        if (await db.PrivacyNoticeEditions.AnyAsync(e => e.EffectiveDate > current.EffectiveDate &&
                e.EffectiveDate <= today, ct))
            return null;

        var edition = revision.HasValue && revision.Value != current.Id
            ? await due.SingleOrDefaultAsync(e => e.Id == revision.Value, ct)
            : current;
        if (edition == null) return null;

        try
        {
            // Validate even when showing an older link. An unsupported current edition must
            // never result in an older one being mistaken for the current text.
            var active = PrivacyNoticePublication.Read(current);
            var content = edition == current ? active : PrivacyNoticePublication.Read(edition);
            var tomorrow = today.AddDays(1);
            var refresh = TimeZoneInfo.ConvertTimeToUtc(tomorrow.ToDateTime(TimeOnly.MinValue),
                TimeZoneInfo.FindSystemTimeZoneById(BrusselsTime.ZoneId));
            return new PrivacyNoticeRead(edition, current, content, now, refresh);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    /// <summary>Serialize version and calendar checks. Reconcile a lost commit response by exact identity.</summary>
    public static async Task<PrivacyNoticeEdition> PublishAsync(RefTestManagementContext db,
        PrivacyNoticePublication candidate, string expectedDigest, CancellationToken ct, TimeProvider? clock = null)
    {
        if (string.IsNullOrWhiteSpace(expectedDigest) || candidate.Digest != expectedDigest ||
            db.ChangeTracker.HasChanges())
            throw new InvalidOperationException("Publication requires a matching review and a clean context.");

        try
        {
            return await db.Database.CreateExecutionStrategy().ExecuteAsync(async token =>
            {
                db.ChangeTracker.Clear();
                await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, token);
                var existing = await ExistingAsync(db, candidate, token);
                if (existing != null) return existing;

                var last = await db.PrivacyNoticeEditions.AsNoTracking()
                    .OrderByDescending(e => e.EffectiveAtUtc).FirstOrDefaultAsync(token);
                var now = await PrivacyNoticeClock.ReadAsync(db, token, clock);
                if (last != null && (candidate.EffectiveAtUtc <= last.EffectiveAtUtc || candidate.EffectiveAtUtc <= now)
                    || await db.RefTests.AnyAsync(t => t.PrivacyNoticeVersion != null &&
                        t.PrivacyNoticeVersion.ToLower() == candidate.NoticeVersion, token))
                    throw new InvalidOperationException("The notice version or effective date is already in use.");

                var edition = PrivacyNoticeEdition.Publish(candidate.NoticeVersion, candidate.EffectiveDate,
                    candidate.EffectiveAtUtc, candidate.Document, candidate.Digest, now);
                _ = PrivacyNoticePublication.Read(edition);
                db.PrivacyNoticeEditions.Add(edition);
                await db.SaveChangesAsync(token);
                if (last != null && candidate.EffectiveAtUtc <= await PrivacyNoticeClock.ReadAsync(db, token, clock))
                    throw new InvalidOperationException("The effective date passed before publication.");
                await transaction.CommitAsync(token);
                return edition;
            }, ct);
        }
        catch (Exception ex) when (ex is DbUpdateException or DbException)
        {
            db.ChangeTracker.Clear();
            return await ExistingAsync(db, candidate, ct)
                ?? throw new InvalidOperationException("The publication was not confirmed. Check before retrying.");
        }
    }

    private static async Task<PrivacyNoticeEdition?> ExistingAsync(RefTestManagementContext db,
        PrivacyNoticePublication candidate, CancellationToken ct)
    {
        var existing = await db.PrivacyNoticeEditions.AsNoTracking()
            .SingleOrDefaultAsync(e => e.NoticeVersion == candidate.NoticeVersion, ct);
        if (existing == null) return null;
        if (existing.Digest != candidate.Digest || existing.Document != candidate.Document ||
            existing.EffectiveDate != candidate.EffectiveDate || existing.EffectiveAtUtc != candidate.EffectiveAtUtc)
            throw new InvalidOperationException("A published version cannot be replaced.");
        _ = PrivacyNoticePublication.Read(existing);
        return existing;
    }
}
