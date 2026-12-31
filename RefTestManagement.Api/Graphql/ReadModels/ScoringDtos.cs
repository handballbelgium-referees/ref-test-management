using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;

/// <summary>Only the safe, reviewed values. No roster or audit identities.</summary>
[GraphQLName("StaffScoringPolicy")]
public sealed record StaffScoringPolicyDto(int PassingPercentage, int Correct, int InCorrect, int NotAnswered,
    bool NegativeScore, bool PenalizeGuessingStrategy, ScoringOrigin Origin, DateTime FrozenAtUtc, int Version)
{
    public static StaffScoringPolicyDto? From(ScoringPolicy? policy) => policy is null ? null :
        new(policy.Rules.PassingPercentage, policy.Rules.Correct, policy.Rules.InCorrect, policy.Rules.NotAnswered,
            policy.Rules.NegativeScore, policy.Rules.PenalizeGuessingStrategy,
            policy.Origin, policy.FrozenAtUtc, policy.Version);
}

public sealed record StaffScoringRead(long Version, StaffScoringPolicyDto? Policy, ScoringOutcome Outcome);
