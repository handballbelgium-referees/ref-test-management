using System.Security.Cryptography;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.RefTests;

/// <summary>Preview the current cohort, then confirm exactly those releases or return the original receipt.</summary>
public sealed class PublishResultsHandler(Func<IPublicationUnitOfWork> open, EmailConfiguration email,
    TimeProvider clock, string actor, Func<bool, CancellationToken, Task<bool>> authorize,
    Func<string, string> protect, Func<string, string?> unprotect,
    Func<PublicationScope, IReadOnlyList<Guid>, CancellationToken, Task> refresh, ISettingsReader? settings = null)
{
    private const string Invalid = "REFTEST_PUBLICATION_INVALID";
    private const string Stale = "REFTEST_PUBLICATION_STALE";
    private const string Forbidden = "REFTEST_PUBLICATION_FORBIDDEN";
    private const string Conflict = "REFTEST_PUBLICATION_CONFLICT";
    private readonly string _actorHash = PublicationPlan.Hash(actor);

    private async Task<int> DelayAsync(CancellationToken ct)
    {
        try
        {
            return settings is null ? email.ScheduledDelayMinutes : (await settings.ReadAsync(ct)).Values.DelayMinutes;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            throw new PublicationCommandException("SETTINGS_UNAVAILABLE");
        }
    }

    public async Task<PublicationPreview> PreviewAsync(PublicationScope scope, int first, int offset, CancellationToken ct,
        string? fingerprint = null)
    {
        if (first is < 1 or > 100 || offset < 0 || fingerprint is { Length: > 4096 })
            throw new PublicationCommandException(Invalid);
        await CheckAsync(scope, false, ct);
        await using var work = open();
        var target = await LoadAsync(scope, work, ct);
        var now = clock.GetUtcNow().UtcDateTime;
        var plan = new PublicationPlan(target, scope.Action, now);
        await CheckAsync(scope, plan.ReleasesAnswers, ct);
        var expires = now.AddMinutes(5);
        var digest = plan.Digest(target, scope, _actorHash, await DelayAsync(ct));
        if (fingerprint is null)
            fingerprint = protect(FormattableString.Invariant($"{expires.Ticks}:{digest}"));
        else
            expires = ValidUntil(fingerprint, digest, clock.GetUtcNow().UtcDateTime)
                ?? throw new PublicationCommandException(Stale);
        return plan.Page(target, fingerprint, expires, first, offset);
    }

    public async Task<PublicationConfirmation> PublishAsync(PublicationScope scope, Guid requestId,
        string fingerprint, CancellationToken ct)
    {
        if (requestId == Guid.Empty || string.IsNullOrWhiteSpace(fingerprint) || fingerprint.Length > 4096)
            throw new PublicationCommandException(Invalid);
        await CheckAsync(scope, false, ct);
        var intent = PublicationPlan.Hash(new { scope, fingerprint });
        await using var work = open();
        if (await work.FindReceiptAsync(requestId, ct) is { } saved)
            return await ReplayAsync(scope, saved, intent, ct);

        var target = await LoadAsync(scope, work, ct);
        var plan = new PublicationPlan(target, scope.Action, clock.GetUtcNow().UtcDateTime);
        await CheckAsync(scope, plan.ReleasesAnswers, ct);
        var delay = await DelayAsync(ct);
        var now = clock.GetUtcNow().UtcDateTime;
        if (!ValidUntil(fingerprint, plan.Digest(target, scope, _actorHash, delay), now).HasValue)
        {
            // A transport retry can miss the receipt, then read the winner's already-published cohort.
            if (await work.FindReceiptAsync(requestId, ct) is { } committed)
                return await ReplayAsync(scope, committed, intent, ct);
            throw new PublicationCommandException(Stale);
        }

        var ids = new List<Guid>();
        int scores = 0, reviews = 0, notifications = 0;
        foreach (var entry in plan.Entries.Where(e => e.Decision.Changed))
        {
            var applied = await ApplyPublication.ApplyWithDelayAsync(entry.Attempt, target.Session, plan.Action, now, delay, work.RefTests, ct);
            if (applied.ScoreReleased != entry.Decision.ScoreReleased || applied.ReviewReleased != entry.Decision.ReviewReleased)
                throw new PublicationCommandException(Stale);
            ids.Add(entry.Attempt.Id);
            if (applied.ScoreReleased) scores++;
            if (applied.ReviewReleased) reviews++;
            if (entry.Row.Notification != PublicationContent.None) notifications++;
        }

        if (ids.Count != 0)
            target.Session?.TouchPublication(now);
        var receipt = new PublicationReceipt(requestId, _actorHash, intent, scores, reviews, notifications, now,
            scope.Id, target.Session?.PublicationCycle);
        work.RecordReceipt(receipt);
        try
        {
            await work.CommitAsync(ct);
        }
        catch (PublicationConflictException)
        {
            // The same authorized transport retry may have won. Never recompute and publish a changed cohort.
            await using var read = open();
            if (await read.FindReceiptAsync(requestId, ct) is { } winner)
                return await ReplayAsync(scope, winner, intent, ct);
            throw new PublicationCommandException(Stale);
        }

        var refreshFailed = false;
        if (ids.Count != 0)
        {
            try
            {
                await refresh(scope, ids, ct);
            }
            catch (Exception) when (!ct.IsCancellationRequested)
            {
                refreshFailed = true;
            }
        }
        return new(scores, reviews, notifications, false, refreshFailed);
    }

    private async Task CheckAsync(PublicationScope scope, bool implicitReview, CancellationToken ct)
    {
        if (scope.Id == Guid.Empty || !Enum.IsDefined(scope.Action))
            throw new PublicationCommandException(Invalid);
        if (string.IsNullOrWhiteSpace(actor) ||
            !await authorize(implicitReview || scope.Action != ReleaseAction.Score, ct))
            throw new PublicationCommandException(Forbidden);
    }

    private static async Task<PublicationTarget> LoadAsync(PublicationScope scope, IPublicationUnitOfWork work,
        CancellationToken ct) => await work.LoadAsync(scope.Id, scope.InSession, ct)
            ?? throw new PublicationCommandException(Forbidden);

    private async Task<PublicationConfirmation> ReplayAsync(PublicationScope scope, PublicationReceipt saved,
        string intent, CancellationToken ct)
    {
        if (!saved.Matches(_actorHash, intent))
            throw new PublicationCommandException(Conflict);
        await CheckAsync(scope, saved.ReviewsReleased > 0, ct);
        return new(saved.ScoresReleased, saved.ReviewsReleased, saved.Notifications, true, false);
    }

    private DateTime? ValidUntil(string fingerprint, string digest, DateTime nowUtc)
    {
        string? value;
        try { value = unprotect(fingerprint); }
        catch (Exception ex) when (ex is CryptographicException or FormatException or ArgumentException)
        {
            return null;
        }
        var parts = value?.Split(':');
        return parts is [var expiry, var expected] && long.TryParse(expiry, out var ticks) &&
            nowUtc.Ticks < ticks && ticks <= nowUtc.AddMinutes(5).Ticks && expected == digest
                ? new DateTime(ticks, DateTimeKind.Utc) : null;
    }
}
