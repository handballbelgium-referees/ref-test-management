using System.Text.Json;
using System.Text.Json.Serialization;

namespace Handball.Belgium.RefTestManagement.Domain.RefTests;

/// <summary>Configuration before selecting a sitting, time window, roster or approval route.</summary>
public sealed record ReusableExamConfiguration
{
    // At most 200 numbers of 256 UTF-16 units, even if each unit is escaped as six characters.
    public const int MaxDocumentLength = 320 * 1024;
    private const int Format = 1;

    public ReusableExamConfiguration(QuestionSelectionSpec questions, int maxTimeInMinutes,
        InvitationMode invitationMode, bool sendAutomatedResults,
        ScoringRules? scoringOverride = null, PublicationRules? publicationOverride = null)
    {
        ArgumentNullException.ThrowIfNull(questions);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTimeInMinutes);
        if (!Enum.IsDefined(invitationMode))
            throw new ArgumentOutOfRangeException(nameof(invitationMode));
        if (scoringOverride?.ValidationError() is not null)
            throw new ArgumentException("Invalid scoring rules.", nameof(scoringOverride));
        // A shared configuration can be valid in just one destination. Recheck when applying.
        if (publicationOverride is not null && !publicationOverride.IsValid(false) && !publicationOverride.IsValid(true))
            throw new ArgumentException("Invalid publication rules.", nameof(publicationOverride));

        Questions = questions;
        MaxTimeInMinutes = maxTimeInMinutes;
        InvitationMode = invitationMode;
        SendAutomatedResults = sendAutomatedResults;
        ScoringOverride = scoringOverride;
        PublicationOverride = publicationOverride;
    }

    public QuestionSelectionSpec Questions { get; }
    public int MaxTimeInMinutes { get; }
    public InvitationMode InvitationMode { get; }
    public bool SendAutomatedResults { get; }
    public ScoringRules? ScoringOverride { get; }
    public PublicationRules? PublicationOverride { get; }

    // Persist only editable scoring choices. The fixed reward is owned by the scoring policy.
    private sealed record CustomScoring(int PassingPercentage, int InCorrect, int NotAnswered,
        bool NegativeScore, bool PenalizeGuessingStrategy);

    private sealed record Document(int Version, QuestionSelectionSpec Questions, int MaxTimeInMinutes,
        InvitationMode InvitationMode, bool SendAutomatedResults, CustomScoring? ScoringOverride,
        PublicationRules? PublicationOverride);

    private static readonly JsonSerializerOptions Options = new()
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        RespectRequiredConstructorParameters = true,
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        MaxDepth = 8
    };

    public string Serialize()
    {
        var scoring = ScoringOverride is { } s
            ? new CustomScoring(s.PassingPercentage, s.InCorrect, s.NotAnswered, s.NegativeScore, s.PenalizeGuessingStrategy)
            : null;
        return JsonSerializer.Serialize(new Document(Format, Questions, MaxTimeInMinutes, InvitationMode,
            SendAutomatedResults, scoring, PublicationOverride), Options);
    }

    public static ReusableExamConfiguration Deserialize(string json)
    {
        if (string.IsNullOrEmpty(json) || json.Length > MaxDocumentLength)
            throw new JsonException("Invalid template document size.");
        try
        {
            var document = JsonSerializer.Deserialize<Document>(json, Options);
            if (document?.Version != Format)
                throw new JsonException("Unsupported template format.");
            var scoring = document.ScoringOverride is { } s
                ? new ScoringRules(s.PassingPercentage, 1, s.InCorrect, s.NotAnswered, s.NegativeScore, s.PenalizeGuessingStrategy)
                : null;
            return new(document.Questions, document.MaxTimeInMinutes, document.InvitationMode,
                document.SendAutomatedResults, scoring, document.PublicationOverride);
        }
        catch (ArgumentException)
        {
            throw new JsonException("Invalid template configuration.");
        }
    }
}
