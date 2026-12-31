using System.Data;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.AuditLog;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure;

/// <summary>Offline adoption only. Neither a normal restart nor the schema migration chooses rules.</summary>
public static class ScoringPolicyUpgrade
{
    private static IQueryable<RefTest> Eligible(RefTestManagementContext db) =>
        db.RefTests.Where(t => !t.IsAnonymized && (t.ExamSessionEntryId == null ||
            db.ExamSessionEntries.Any(e => e.Id == t.ExamSessionEntryId && e.Disposition == ExamEntryDisposition.Active)));

    private static IQueryable<RefTest> Missing(RefTestManagementContext db) =>
        Eligible(db).Where(t => t.Status != RefTestStatus.Completed && t.ScoringPolicy == null);

    public static async Task EnsureReadyAsync(RefTestManagementContext db, CancellationToken cancellationToken)
    {
        var attempts = await Missing(db).CountAsync(cancellationToken);
        var sessions = 0;
        // Settings are a single converted JSON value. Stream them without loading any roster data.
        await foreach (var settings in db.ExamSessions.Select(s => s.Settings)
                           .AsAsyncEnumerable().WithCancellation(cancellationToken))
            if (settings.ScoringPolicy is null)
                sessions++;

        if (attempts != 0 || sessions != 0)
            throw new InvalidOperationException(
                $"Missing scoring policies for {attempts} attempts and {sessions} sessions. " +
                "Drain active exams on the previous release, then run --migrate --initialize-scoring offline.");
    }

    /// <summary>Use a dedicated migration context with no pending application changes.</summary>
    public static Task InitializeAsync(RefTestManagementContext db, ScoringPolicy verified, CancellationToken cancellationToken)
    {
        if (verified.Origin != ScoringOrigin.Upgrade || db.ChangeTracker.HasChanges())
            throw new InvalidOperationException("A verified upgrade policy and clean migration context are required.");

        return db.Database.CreateExecutionStrategy().ExecuteAsync(async ct =>
        {
            db.ChangeTracker.Clear();
            await using var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
            if (await Eligible(db).AnyAsync(t => t.Status == RefTestStatus.InProgress, ct))
                throw new InvalidOperationException("Finish all running RefTests before initializing scoring.");

            var sessions = await db.ExamSessions.ToDictionaryAsync(s => s.Id, ct);
            var linked = from attempt in Eligible(db)
                         join entry in db.ExamSessionEntries on attempt.ExamSessionEntryId equals entry.Id
                         where attempt.ScoringPolicy != null
                         select new { entry.SessionId, attempt.ScoringPolicy };
            await foreach (var child in linked.AsAsyncEnumerable().WithCancellation(ct))
            {
                var proposed = sessions[child.SessionId].Settings.ScoringPolicy ?? verified;
                if (child.ScoringPolicy!.Rules != proposed.Rules)
                    throw new InvalidOperationException("Resolve conflicting session and attempt scoring rules before adoption.");
            }

            var sessionCount = 0;
            foreach (var session in sessions.Values.Where(s => s.Settings.ScoringPolicy is null))
            {
                session.AdoptScoringPolicy(verified);
                sessionCount++;
            }

            var pending = from attempt in Missing(db)
                          join entry in db.ExamSessionEntries on attempt.ExamSessionEntryId equals entry.Id into entries
                          from entry in entries.DefaultIfEmpty()
                          select new { Attempt = attempt, SessionId = (Guid?)entry.SessionId };
            var attemptCount = 0;
            await foreach (var item in pending.AsAsyncEnumerable().WithCancellation(ct))
            {
                item.Attempt.AdoptScoringPolicy(item.SessionId is { } id ? sessions[id].Settings.ScoringPolicy! : verified);
                attemptCount++;
            }

            if (sessionCount + attemptCount > 0)
            {
                db.AuditEvents.Add(new AuditEvent
                {
                    StreamId = Guid.NewGuid().ToString(),
                    Version = 1,
                    Type = "ScoringPolicyUpgrade",
                    Timestamp = verified.FrozenAtUtc,
                    ActorName = "System",
                    Data = JsonSerializer.Serialize(new { verified, sessionCount, attemptCount })
                });
                await db.SaveChangesAsync(ct);
            }

            await EnsureReadyAsync(db, ct);
            await transaction.CommitAsync(ct);
        }, cancellationToken);
    }
}
