namespace Handball.Belgium.RefTestManagement.Domain.RefTests;

public enum PublicationTrigger { Completion = 1, Manual, SessionClose, Adoption }
public enum PublicationContent { None, Score, FullReview }

/// <summary>One committed disclosure. An adoption time records the cutover, not an inferred historic send.</summary>
public sealed record PublicationStamp(DateTime AtUtc, PublicationTrigger Trigger, long? Cycle)
{
    internal bool IsValid(bool inSession) =>
        AtUtc != default && AtUtc.Kind == DateTimeKind.Utc && Enum.IsDefined(Trigger) &&
        (inSession ? Cycle is > 0 : Cycle is null && Trigger != PublicationTrigger.SessionClose);
}

/// <summary>Release facts belong to a single completion. Never infer them from email or a passing grade.</summary>
public sealed record PublicationState(Guid CompletionKey, PublicationStamp? Score = null, PublicationStamp? Review = null)
{
    public bool IsValidFor(Guid key, PublicationPolicy policy) =>
        key != Guid.Empty && CompletionKey == key &&
        (Score is null || ValidStamp(Score, policy.Rules.Score, policy)) &&
        (Review is null || (Score is not null && Review.AtUtc >= Score.AtUtc &&
            !(Review.Cycle < Score.Cycle) && ValidStamp(Review, policy.Rules.Review, policy) &&
            (Review.Trigger != PublicationTrigger.Adoption || Score == Review) &&
            (!policy.InSession || Review.Trigger != PublicationTrigger.Completion)));

    private static bool ValidStamp(PublicationStamp stamp, PublicationMode mode, PublicationPolicy policy) =>
        stamp.IsValid(policy.InSession) && stamp.AtUtc >= policy.FrozenAtUtc && stamp.Trigger switch
        {
            PublicationTrigger.Adoption => policy.Origin == PublicationOrigin.Upgrade &&
                policy.Rules == new PublicationRules(PublicationMode.Immediate, PublicationMode.Manual) &&
                stamp.AtUtc == policy.FrozenAtUtc,
            PublicationTrigger.Completion => mode == PublicationMode.Immediate,
            PublicationTrigger.SessionClose => mode == PublicationMode.SessionClose,
            PublicationTrigger.Manual => mode == PublicationMode.Manual,
            _ => false
        };

    public PublicationContent Content => Review is not null ? PublicationContent.FullReview :
        Score is not null ? PublicationContent.Score : PublicationContent.None;
}
