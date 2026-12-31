using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;

/// <summary>Comparison only. An older client can omit the echo when using server defaults.</summary>
public sealed record ExpectedScoringDefaultsInput(int PassingPercentage, int Correct, int InCorrect, int NotAnswered,
    bool NegativeScore, bool PenalizeGuessingStrategy)
{
    internal ScoringRules ToRules() =>
        new(PassingPercentage, Correct, InCorrect, NotAnswered, NegativeScore, PenalizeGuessingStrategy);
}

/// <summary>All five fields are required for an override. The fixed reward is server-owned.</summary>
public sealed record RefTestScoringInput(int PassingPercentage, int InCorrect, int NotAnswered,
    bool NegativeScore, bool PenalizeGuessingStrategy)
{
    internal ScoringRules ToRules() =>
        new(PassingPercentage, 1, InCorrect, NotAnswered, NegativeScore, PenalizeGuessingStrategy);
}
