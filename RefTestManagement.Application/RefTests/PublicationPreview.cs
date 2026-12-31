using System.Security.Cryptography;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.RefTests;

public enum ReleaseAction { Score, Review, Both }

public sealed record PublicationScope(Guid Id, bool InSession, ReleaseAction Action);

/// <summary>Excluded members never enter this projection. No score, answer, credential or completion ID is included.</summary>
public sealed record PublicationPreviewRow(string FullName, bool Completed, bool PreviouslyScored, bool PreviouslyReviewed,
    bool ReleasesScore, bool ReleasesReview, PublicationBlock Reason, PublicationContent Notification, bool NeedsReview);

public sealed record PublicationPreview(string Fingerprint, DateTime ExpiresAtUtc, long? Cycle, bool Closed,
    int Eligible, int AlreadyReleased, int Excluded, int Blocked, int Scores, int Reviews, int ScoreEmails,
    int ReviewEmails, bool ImplicitReview, int TotalCount, IReadOnlyList<PublicationPreviewRow> Rows);

public sealed record PublicationConfirmation(int ScoresReleased, int ReviewsReleased, int Notifications,
    bool Replayed, bool RefreshFailed);

public sealed class PublicationCommandException(string code) : Exception(code)
{
    public string Code { get; } = code;
}

/// <summary>Plan against the full roster before applying the page limit or changing any aggregate.</summary>
internal sealed class PublicationPlan
{
    internal sealed record Entry(RefTest Attempt, PublicationDecision Decision, PublicationPreviewRow Row);
    internal List<Entry> Entries { get; } = [];
    internal bool ReleasesAnswers => Entries.Any(e => e.Decision.ReviewReleased);
    internal PublicationAction Action { get; }

    internal PublicationPlan(PublicationTarget target, ReleaseAction action, DateTime now)
    {
        Action = action switch
        {
            ReleaseAction.Score => PublicationAction.Score,
            ReleaseAction.Review => PublicationAction.Review,
            ReleaseAction.Both => PublicationAction.Both,
            _ => throw new PublicationCommandException("REFTEST_PUBLICATION_INVALID")
        };
        foreach (var attempt in target.Attempts)
        {
            var completed = attempt.Status == RefTestStatus.Completed;
            var state = attempt.PublicationState;
            var decision = completed
                ? PublicationDecision.Evaluate(attempt.PublicationPolicy, state, attempt.PublicationKey ?? Guid.Empty,
                    !attempt.IsAnonymized, target.Session?.PublicationCycle, target.Session?.PublicationClosedAtUtc != null,
                    Action, now)
                : new PublicationDecision(null, false, false, PublicationBlock.Incomplete);
            var notification = attempt.SendResultsAutomatically && !attempt.PublicationNeedsReview
                ? decision.Notification : PublicationContent.None;
            var row = new PublicationPreviewRow(attempt.FullName, completed, state?.Score != null, state?.Review != null,
                decision.ScoreReleased, decision.ReviewReleased, decision.Block, notification, attempt.PublicationNeedsReview);
            Entries.Add(new(attempt, decision, row));
        }
    }

    internal PublicationPreview Page(PublicationTarget target, string fingerprint, DateTime expires, int first, int offset)
    {
        var eligible = Entries.Count(e => e.Decision.Changed);
        var released = Entries.Count(e => e.Decision.Block == PublicationBlock.AlreadyReleased);
        return new(fingerprint, expires, target.Session?.PublicationCycle, target.Session?.PublicationClosedAtUtc != null,
            eligible, released, target.ExcludedCount, Entries.Count - eligible - released,
            Entries.Count(e => e.Decision.ScoreReleased), Entries.Count(e => e.Decision.ReviewReleased),
            Entries.Count(e => e.Row.Notification == PublicationContent.Score),
            Entries.Count(e => e.Row.Notification == PublicationContent.FullReview),
            Action == PublicationAction.Score && ReleasesAnswers, Entries.Count,
            [.. Entries.Skip(offset).Take(first).Select(e => e.Row)]);
    }

    // Hash only nonpersonal facts. Re-evaluating the plan must not bind to new hypothetical release times.
    internal string Digest(PublicationTarget target, PublicationScope scope, string actorHash, int delay) =>
        Hash(new
        {
            actorHash, scope, delay, target.ExcludedCount, target.Session?.Version,
            target.Session?.PublicationRevision, target.Session?.PublicationCycle, target.Session?.PublicationClosedAtUtc,
            members = Entries.OrderBy(e => e.Attempt.Id).Select(e => new
            {
                e.Attempt.Id, e.Attempt.Version, e.Attempt.PublicationKey, e.Attempt.PublicationState,
                e.Attempt.PublicationPolicy, e.Attempt.SendResultsAutomatically, e.Attempt.PublicationNeedsReview,
                e.Decision.ScoreReleased, e.Decision.ReviewReleased, e.Decision.Block, e.Row.Notification
            })
        });

    internal static string Hash<T>(T value) => Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));
}
