using System.Buffers.Binary;
using System.Data;
using System.Security.Cryptography;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure;

/// <summary>Offline cutover only. A normal startup must never interpret email as publication evidence.</summary>
public static class PublicationUpgrade
{
    private static IQueryable<RefTest> Eligible(RefTestManagementContext db) =>
        db.RefTests.Where(t => !t.IsAnonymized && (t.ExamSessionEntryId == null ||
            db.ExamSessionEntries.Any(e => e.Id == t.ExamSessionEntryId && e.Disposition == ExamEntryDisposition.Active)));

    private sealed record Sitting(PublicationPolicy Policy, long Cycle, bool Closed, bool Exposed);

    public static async Task EnsureReadyAsync(RefTestManagementContext db, CancellationToken cancellationToken)
    {
        // Settings are one converted JSON column. Keep only the publication fields for each sitting.
        var sessions = new Dictionary<Guid, Sitting>();
        var invalidSessions = 0;
        var snapshots = db.ExamSessions.Select(s => new
        {
            s.Id, s.Settings, s.PublicationCycle, s.PublicationRevision, s.PublicationClosedAtUtc, s.AnswerKeyExposed
        });
        await foreach (var row in snapshots.AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            if (row.Settings.PublicationPolicy is not { InSession: true } policy ||
                row.PublicationCycle <= 0 || row.PublicationRevision <= 0)
                invalidSessions++;
            else
                sessions.Add(row.Id, new(policy, row.PublicationCycle, row.PublicationClosedAtUtc.HasValue, row.AnswerKeyExposed));
        }

        // Never materialize contacts, answers or grades for the startup check.
        var invalidAttempts = 0;
        var attempts = from t in Eligible(db)
                       join e in db.ExamSessionEntries on t.ExamSessionEntryId equals e.Id into entries
                       from entry in entries.DefaultIfEmpty()
                       select new
                       {
                           t.Id, t.Status, t.CompletionId, t.CompletedAt, SessionId = (Guid?)entry.SessionId,
                           t.PublicationPolicy, t.PublicationKey, t.PublicationNeedsReview,
                           t.ScorePublishedAtUtc, t.ScorePublicationTrigger, t.ScorePublicationCycle,
                           t.ReviewPublishedAtUtc, t.ReviewPublicationTrigger, t.ReviewPublicationCycle
                       };
        await foreach (var row in attempts.AsAsyncEnumerable().WithCancellation(cancellationToken))
        {
            var session = row.SessionId is { } id ? sessions.GetValueOrDefault(id) : null;
            var score = Stamp(row.ScorePublishedAtUtc, row.ScorePublicationTrigger, row.ScorePublicationCycle);
            var review = Stamp(row.ReviewPublishedAtUtc, row.ReviewPublicationTrigger, row.ReviewPublicationCycle);
            if (row.PublicationPolicy is not { } policy || policy.InSession != row.SessionId.HasValue ||
                policy.InSession && (session is null || score?.Trigger != PublicationTrigger.Adoption && policy != session.Policy))
            {
                invalidAttempts++;
                continue;
            }

            if (row.Status != RefTestStatus.Completed)
            {
                if (row.CompletedAt != null || row.CompletionId != null || row.PublicationKey != null ||
                    score != null || review != null || row.PublicationNeedsReview)
                    invalidAttempts++;
                continue;
            }

            if (row.CompletedAt is not { } completed || completed == default || row.PublicationKey is not { } key ||
                key == Guid.Empty || key != (row.CompletionId ?? LegacyKey(row.Id, completed)) ||
                row.CompletionId is null && score?.Trigger != PublicationTrigger.Adoption ||
                row.PublicationNeedsReview && score?.Trigger != PublicationTrigger.Adoption ||
                policy.Rules.Score == PublicationMode.Immediate && score is null ||
                policy.Rules.Review == PublicationMode.Immediate && review is null ||
                review is not null && session is { Exposed: false })
            {
                invalidAttempts++;
                continue;
            }

            // Validate committed stamps against the current cycle without advancing pending decisions.
            var state = new PublicationState(key, score, review);
            if (PublicationDecision.ReadContent(policy, state, key, true, session?.Cycle, session?.Closed ?? false,
                    DateTime.SpecifyKind(DateTime.MaxValue, DateTimeKind.Utc)) != state.Content)
                invalidAttempts++;
        }

        if (invalidAttempts != 0 || invalidSessions != 0)
            throw new InvalidOperationException(
                $"Missing or inconsistent publication for {invalidAttempts} attempts and {invalidSessions} sessions. " +
                "Verify scoring and publication history, then run --migrate --initialize-publication offline.");
    }

    private static PublicationStamp? Stamp(DateTime? at, PublicationTrigger? trigger, long? cycle) =>
        at == null && trigger == null && cycle == null ? null : new(at ?? default, trigger ?? default, cycle);

    /// <summary>Initialize only missing snapshots. Previously adopted or newly created decisions are authoritative.</summary>
    public static Task InitializeAsync(RefTestManagementContext db, DateTime nowUtc, CancellationToken cancellationToken)
    {
        if (nowUtc == default || nowUtc.Kind != DateTimeKind.Utc || db.ChangeTracker.HasChanges())
            throw new InvalidOperationException("A UTC cutover and clean migration context are required.");

        var cutover = nowUtc.AddTicks(-(nowUtc.Ticks % TimeSpan.TicksPerSecond));
        return db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            await ScoringPolicyUpgrade.EnsureReadyAsync(db, ct);

            var sessions = await db.ExamSessions.ToDictionaryAsync(s => s.Id, ct);
            var sessionCount = 0;
            foreach (var session in sessions.Values.Where(s => s.Settings.PublicationPolicy is null))
            {
                session.AdoptPublication(RefTestPublicationDefaults.Adopt(true, false, cutover),
                    session.Settings.Schedule?.StartBeforeUtc ?? cutover);
                sessionCount++;
            }

            // Only the nonpersonal exposure flag survives withdrawal. An excluded entry never receives a grant.
            var evidence = from attempt in db.RefTests
                           join entry in db.ExamSessionEntries on attempt.ExamSessionEntryId equals entry.Id
                           where attempt.ReviewPublishedAtUtc != null ||
                                 (attempt.PublicationPolicy == null && attempt.Status == RefTestStatus.Completed &&
                                  attempt.ResultsSentAt != null)
                           select new
                           {
                               entry.SessionId, attempt.ReviewPublishedAtUtc, attempt.StartedAt,
                               attempt.CompletedAt, attempt.ResultsSentAt
                           };
            await foreach (var row in evidence.AsAsyncEnumerable().WithCancellation(ct))
                if (row.ReviewPublishedAtUtc.HasValue || Delivered(row.StartedAt, row.CompletedAt, row.ResultsSentAt, nowUtc))
                    sessions[row.SessionId].MarkAnswerKeyExposed();

            var missing = from attempt in Eligible(db).Where(t => t.PublicationPolicy == null)
                          join entry in db.ExamSessionEntries on attempt.ExamSessionEntryId equals entry.Id into entries
                          from entry in entries.DefaultIfEmpty()
                          select new { Attempt = attempt, SessionId = (Guid?)entry.SessionId };
            var attemptCount = 0;
            var reviewCount = 0;
            var ambiguousCount = 0;
            await foreach (var row in missing.AsAsyncEnumerable().WithCancellation(ct))
            {
                var attempt = row.Attempt;
                var session = row.SessionId is { } id ? sessions[id] : null;
                if (attempt.Status == RefTestStatus.Completed)
                {
                    var state = AdoptCompletion(attempt, session?.PublicationCycle, cutover, nowUtc);
                    var ambiguous = state.Review is null && attempt.ResultsSentAt.HasValue;
                    attempt.AdoptPublication(RefTestPublicationDefaults.Adopt(session is not null, true, cutover),
                        state, ambiguous);
                    if (state.Review is not null)
                        reviewCount++;
                    if (ambiguous)
                        ambiguousCount++;
                }
                else
                {
                    var policy = session?.Settings.PublicationPolicy ?? RefTestPublicationDefaults.Adopt(false, false, cutover);
                    attempt.AdoptPublication(policy, null, false);
                }
                attemptCount++;
            }

            if (db.ChangeTracker.HasChanges())
            {
                db.AuditEvents.Add(new AuditEvent
                {
                    StreamId = Guid.NewGuid().ToString(),
                    Version = 1,
                    Type = "PublicationUpgrade",
                    Timestamp = cutover,
                    ActorName = "System",
                    Data = JsonSerializer.Serialize(new { sessionCount, attemptCount, reviewCount, ambiguousCount })
                });
                await db.SaveChangesAsync(ct);
            }

            await EnsureReadyAsync(db, ct);
            await transaction.CommitAsync(ct);
        }, cancellationToken);
    }

    private static PublicationState AdoptCompletion(RefTest attempt, long? cycle, DateTime cutover, DateTime nowUtc)
    {
        if (attempt.CompletedAt is not { } completed || completed == default || attempt.CompletionId == Guid.Empty)
            throw new InvalidOperationException("Resolve incomplete completion history before publication adoption.");

        var key = attempt.CompletionId ?? LegacyKey(attempt.Id, completed);
        var stamp = new PublicationStamp(cutover, PublicationTrigger.Adoption, cycle);
        var delivered = Delivered(attempt.StartedAt, completed, attempt.ResultsSentAt, nowUtc);
        return new PublicationState(key, stamp, delivered ? stamp : null);
    }

    // Resets clear the send stamp. Anything before this completion or after cutover is ambiguous.
    private static bool Delivered(DateTime? started, DateTime? completed, DateTime? sent, DateTime nowUtc) =>
        completed is { } finish && finish != default && started <= finish && sent >= finish && sent <= nowUtc;

    // Pre-scoring completions have no ID. Rebuilding the same store must derive the same identity
    // without assigning a new scoring completion or depending on the time the migration was run.
    private static Guid LegacyKey(Guid attemptId, DateTime completed)
    {
        Span<byte> input = stackalloc byte[24];
        attemptId.TryWriteBytes(input);
        BinaryPrimitives.WriteInt64BigEndian(input[16..], completed.Ticks);
        return new Guid(SHA256.HashData(input).AsSpan(0, 16));
    }
}
