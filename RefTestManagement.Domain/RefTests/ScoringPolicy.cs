using System.Text.Json.Serialization;

namespace Handball.Belgium.RefTestManagement.Domain.RefTests;

public enum ScoringOrigin { Deployment = 1, Override = 2, Upgrade = 3 }

/// <summary>Value equality deliberately excludes who chose the rules and when.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ScoringRules(
    [property: JsonRequired] int PassingPercentage,
    [property: JsonRequired] int Correct,
    [property: JsonRequired] int InCorrect,
    [property: JsonRequired] int NotAnswered,
    [property: JsonRequired] bool NegativeScore,
    [property: JsonRequired] bool PenalizeGuessingStrategy)
{
    public string? ValidationError() => this switch
    {
        { PassingPercentage: < 0 or > 100 } => nameof(PassingPercentage),
        { Correct: not 1 } => nameof(Correct),
        { InCorrect: not (0 or -1) } => nameof(InCorrect),
        { NotAnswered: not (0 or -1) } => nameof(NotAnswered),
        { InCorrect: 0, PenalizeGuessingStrategy: false } => "InCorrect / PenalizeGuessingStrategy",
        { InCorrect: 0, NotAnswered: 0, NegativeScore: true } => "NegativeScore / InCorrect / NotAnswered",
        _ => null
    };
}

/// <summary>Frozen at confirmation. Deserialization must also enforce the version and invariants.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record ScoringPolicy
{
    [JsonConstructor]
    public ScoringPolicy(ScoringRules rules, ScoringOrigin origin, DateTime frozenAtUtc, int version)
    {
        ArgumentNullException.ThrowIfNull(rules);
        if (rules.ValidationError() is { } error)
            throw new ArgumentException(error, nameof(rules));
        if (!Enum.IsDefined(origin) || version != 1 || frozenAtUtc.Kind != DateTimeKind.Utc || frozenAtUtc == default)
            throw new ArgumentException("Invalid scoring policy metadata.");
        Rules = rules;
        Origin = origin;
        FrozenAtUtc = frozenAtUtc;
        Version = version;
    }

    public ScoringRules Rules { get; }
    public ScoringOrigin Origin { get; }
    public DateTime FrozenAtUtc { get; }
    public int Version { get; }

    /// <summary>IHF awards points. Compare the exact ratio before any display rounding.</summary>
    public (double Percentage, bool Passed) Grade(int score, int total)
    {
        if (total <= 0 || score > total || (score < 0 && !Rules.NegativeScore))
            throw new InvalidOperationException("Invalid IHF score or total.");
        return (100d * score / total, 100L * score >= (long)Rules.PassingPercentage * total);
    }
}
