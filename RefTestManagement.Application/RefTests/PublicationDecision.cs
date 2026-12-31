using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.RefTests;

public enum PublicationAction { Automatic, Score, Review, Both }
public enum PublicationBlock { None, InvalidState, Inactive, AlreadyReleased, NotManual, AwaitingScore, AwaitingClose, AwaitingStaff, Incomplete }

/// <summary>Proposed transitions only. Reads must use persisted stamps, never a hypothetical evaluation.</summary>
public sealed record PublicationDecision(PublicationState? State, bool ScoreReleased, bool ReviewReleased, PublicationBlock Block)
{
    public bool Changed => ScoreReleased || ReviewReleased;
    public PublicationContent Notification => ReviewReleased ? PublicationContent.FullReview :
        ScoreReleased ? PublicationContent.Score : PublicationContent.None;

    public static PublicationContent ReadContent(PublicationPolicy? policy, PublicationState? current, Guid key,
        bool active, long? cycle, bool closed, DateTime nowUtc) =>
        ReadAvailability(policy, current, key, active, cycle, closed, nowUtc) ?? PublicationContent.None;

    /// <summary>Null denotes unavailable evidence. None denotes a valid, pending result.</summary>
    public static PublicationContent? ReadAvailability(PublicationPolicy? policy, PublicationState? current, Guid key,
        bool active, long? cycle, bool closed, DateTime nowUtc) =>
        active && policy is not null && current is not null && Valid(policy, current, key, cycle, closed, nowUtc)
            ? current.Content : null;

    private static bool Valid(PublicationPolicy policy, PublicationState current, Guid key,
        long? cycle, bool closed, DateTime nowUtc) =>
        current.IsValidFor(key, policy) && nowUtc.Kind == DateTimeKind.Utc && nowUtc >= policy.FrozenAtUtc &&
        (policy.InSession ? cycle is > 0 : cycle is null && !closed) &&
        !(current.Score?.Cycle > cycle || current.Review?.Cycle > cycle ||
          current.Score?.AtUtc > nowUtc || current.Review?.AtUtc > nowUtc) &&
        (!policy.InSession || closed ||
            ((current.Score?.Trigger != PublicationTrigger.SessionClose || current.Score.Cycle < cycle) &&
             (current.Review is null || current.Review.Trigger == PublicationTrigger.Adoption || current.Review.Cycle < cycle)));

    public static PublicationDecision Evaluate(PublicationPolicy? policy, PublicationState? current, Guid key,
        bool active, long? cycle, bool closed, PublicationAction action, DateTime nowUtc)
    {
        PublicationDecision Hold(PublicationBlock reason) => new(current, false, false, reason);

        if (!active)
            return Hold(PublicationBlock.Inactive);
        if (policy is null || current is null || !Enum.IsDefined(action) ||
            !Valid(policy, current, key, cycle, closed, nowUtc))
            return Hold(PublicationBlock.InvalidState);

        var automatic = action == PublicationAction.Automatic;
        var askScore = action is PublicationAction.Score or PublicationAction.Both;
        var askReview = action is PublicationAction.Review or PublicationAction.Both;
        var rules = policy.Rules;
        if (current.Review is not null || (current.Score is not null && action == PublicationAction.Score))
            return Hold(PublicationBlock.AlreadyReleased);

        if (current.Score is null && askScore && rules.Score != PublicationMode.Manual ||
            askReview && rules.Review != PublicationMode.Manual)
            return Hold(PublicationBlock.NotManual);

        PublicationStamp? Release(PublicationMode mode, bool requested) => mode switch
        {
            PublicationMode.Manual when requested => new(nowUtc, PublicationTrigger.Manual, cycle),
            PublicationMode.Immediate when automatic => new(nowUtc, PublicationTrigger.Completion, cycle),
            PublicationMode.SessionClose when closed => new(nowUtc, PublicationTrigger.SessionClose, cycle),
            _ => null
        };

        // A joint request cannot partially succeed. A manual score may itself unlock an at-close review.
        if (askReview && policy.InSession && !closed)
            return Hold(PublicationBlock.AwaitingClose);
        if (action == PublicationAction.Review && current.Score is null)
            return Hold(PublicationBlock.AwaitingScore);

        var score = current.Score ?? Release(rules.Score, askScore);
        if (score is null)
            return Hold(rules.Score == PublicationMode.SessionClose ? PublicationBlock.AwaitingClose : PublicationBlock.AwaitingScore);

        var review = Release(rules.Review, askReview);
        if (current.Score is not null && review is null)
            return Hold(rules.Review == PublicationMode.SessionClose ? PublicationBlock.AwaitingClose : PublicationBlock.AwaitingStaff);

        var next = current with { Score = score, Review = review };
        return next.IsValidFor(key, policy)
            ? new(next, current.Score is null, review is not null, PublicationBlock.None)
            : Hold(PublicationBlock.InvalidState);
    }
}
