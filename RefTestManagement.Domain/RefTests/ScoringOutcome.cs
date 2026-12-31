namespace Handball.Belgium.RefTestManagement.Domain.RefTests;

public enum ScoringOutcome { Ungraded, PolicyUnknown, Passed, Failed }

/// <summary>Only a recorded decision can establish a verdict. A missing historical grade is not zero.</summary>
public static class ScoringResults
{
    /// <summary>Validate stored points against their immutable policy. Never repair a disagreement on read.</summary>
    public static ScoringOutcome Verify(bool completed, double? percentage, ScoringPolicy? policy,
        bool? passed, Guid? completionId, int? points, int? total)
    {
        var outcome = Read(completed, percentage, policy, passed, completionId);
        if (outcome is ScoringOutcome.Passed or ScoringOutcome.Failed)
        {
            if (points is null || total is null ||
                policy!.Grade(points.Value, total.Value) != (percentage!.Value, passed!.Value))
                throw new InvalidOperationException("Inconsistent scoring result.");
        }
        return outcome;
    }

    public static ScoringOutcome Read(bool completed, double? percentage, ScoringPolicy? policy,
        bool? passed, Guid? completionId)
    {
        if (percentage is null && passed is null && completionId is null && (!completed || policy is null))
            return ScoringOutcome.Ungraded;
        if (completed && percentage is double value && double.IsFinite(value))
        {
            if (policy is null && passed is null && completionId is null)
                return ScoringOutcome.PolicyUnknown;
            if (policy is not null && passed.HasValue && completionId.HasValue && completionId != Guid.Empty &&
                value <= 100 && (value >= 0 || policy.Rules.NegativeScore))
                return passed.Value ? ScoringOutcome.Passed : ScoringOutcome.Failed;
        }

        throw new InvalidOperationException("Incomplete scoring result.");
    }
}
