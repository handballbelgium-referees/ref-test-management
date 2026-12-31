using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.RefTests;

public enum ScoringError { Invalid, Stale, Forbidden }

public sealed class ScoringException(ScoringError error) : Exception(error.ToString())
{
    public ScoringError Error { get; } = error;
}

public sealed record ScoringReview(ScoringRules? ExpectedDefaults, ScoringRules? Override);

public static class RefTestScoringPolicy
{
    public static ScoringPolicy Confirm(ScoreConfiguration configuration, DateTime nowUtc,
        ScoringReview? review = null, bool canOverride = false)
    {
        var defaults = configuration.ToRules();
        if (review?.Override is not null && !canOverride)
            throw new ScoringException(ScoringError.Forbidden);
        if (defaults.ValidationError() is not null || review?.Override?.ValidationError() is not null ||
            review?.ExpectedDefaults?.ValidationError() is not null ||
            (review?.Override is not null && review.ExpectedDefaults is null))
            throw new ScoringException(ScoringError.Invalid);
        if (review?.ExpectedDefaults is { } expected && expected != defaults)
            throw new ScoringException(ScoringError.Stale);

        return review?.Override is { } custom
            ? new ScoringPolicy(custom, ScoringOrigin.Override, nowUtc, 1)
            : new ScoringPolicy(defaults, ScoringOrigin.Deployment, nowUtc, 1);
    }

    public static ScoringPolicy Adopt(ScoreConfiguration verified, DateTime nowUtc) =>
        new(verified.ToRules(), ScoringOrigin.Upgrade, nowUtc, 1);
}
