using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.RefTests;

public enum PublicationError { Invalid, Stale, Forbidden }

public sealed class PublicationException(PublicationError error) : Exception(error.ToString())
{
    public PublicationError Error { get; } = error;
}

public sealed record PublicationReview(PublicationRules? ExpectedDefaults, int? ExpectedRevision, PublicationRules? Override);

/// <summary>Single source for creation defaults. Previously confirmed policies never read these values again.</summary>
public static class RefTestPublicationDefaults
{
    public const int Revision = 1;

    public static PublicationRules Rules(bool inSession) => new(PublicationMode.Immediate,
        inSession ? PublicationMode.SessionClose : PublicationMode.Manual);

    public static PublicationPolicy Freeze(bool inSession, DateTime nowUtc) =>
        new(Rules(inSession), inSession, PublicationOrigin.Default, nowUtc, Revision);

    /// <summary>Validate the reviewed defaults before resolving a title or drawing questions.</summary>
    public static PublicationPolicy Confirm(bool inSession, DateTime nowUtc, PublicationReview? review = null,
        bool canOverride = false, PublicationRules? effective = null)
    {
        var defaults = effective ?? Rules(inSession);
        if (!defaults.IsValid(inSession))
            throw new PublicationException(PublicationError.Invalid);
        PublicationPolicy FromDefaults() => new(defaults, inSession, PublicationOrigin.Default, nowUtc, Revision);
        if (review?.Override is not null && !canOverride)
            throw new PublicationException(PublicationError.Forbidden);
        if (review?.ExpectedDefaults is not { } expected)
        {
            if (review?.Override is not null || review?.ExpectedRevision is not null)
                throw new PublicationException(PublicationError.Invalid);
            return FromDefaults();
        }

        if (!expected.IsValid(inSession) || review.ExpectedRevision is null ||
            review.Override?.IsValid(inSession) == false)
            throw new PublicationException(PublicationError.Invalid);
        if (review.ExpectedRevision != Revision || expected != defaults)
            throw new PublicationException(PublicationError.Stale);

        return review.Override is { } custom
            ? new PublicationPolicy(custom, inSession, PublicationOrigin.Override, nowUtc, Revision)
            : FromDefaults();
    }

    public static PublicationPolicy Adopt(bool inSession, bool completed, DateTime nowUtc) =>
        new(completed ? new(PublicationMode.Immediate, PublicationMode.Manual) : Rules(inSession),
            inSession, PublicationOrigin.Upgrade, nowUtc, Revision);
}
