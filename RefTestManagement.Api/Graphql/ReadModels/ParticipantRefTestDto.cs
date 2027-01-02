using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;

/// <summary>Availability at the server's observation time, independent of any saved answers.</summary>
public enum ParticipantAvailability
{
    Closed,
    Waiting,
    Ready,
    Running,
    Completed
}

/// <summary>Publication of one part of a completed result, independent of email delivery.</summary>
public enum ParticipantResultAvailability { Unavailable, Pending, Released }

public sealed class ParticipantRefTestDto
{
    public Guid Id { get; init; }
    public string? NoticeOfferRevision { get; init; }

    /// <summary>Only set on an explicit pending confirmation. Never an access credential.</summary>
    public Guid? NoticeReceiptId { get; internal set; }

    public required string Name { get; init; }
    public required string Email { get; init; }

    public int NumberOfQuestions { get; init; }
    public int MaxTimeInMinutes { get; init; }
    public IReadOnlyList<string> QuestionIds { get; init; } = [];

    public required DateTime ServerTimeUtc { get; init; }
    public required DateTime OpensAtUtc { get; init; }
    public required DateTime StartBeforeUtc { get; init; }
    public required string TimeZoneId { get; init; }
    public required ParticipantAvailability Availability { get; init; }
    public ParticipantResultAvailability ScoreAvailability { get; init; }
    public ParticipantResultAvailability ReviewAvailability { get; init; }

    public DateTime? StartedAt { get; init; }
    public RefTestStatus Status { get; init; }
    public int? CurrentQuestionIndex { get; init; }
    public IReadOnlyList<string> SelectedAnswerIds { get; init; } = [];

    public int QuestionTotal { get; init; }
    public int? QuestionScore { get; init; }
    public int? AnswerScore { get; init; }
    public int? AnswerTotal { get; init; }
    public double? Percentage { get; init; }
    public int? PassingPercentage { get; init; }
    public ScoringOutcome? ScoringOutcome { get; init; }

    public bool SendResultsAutomatically { get; init; }
    public bool ResultsSent { get; init; }
}

public sealed class ParticipantQuestionDto
{
    public required string Id { get; init; }
    public string? Number { get; init; }
    public required IDictionary<string, string> Phrase { get; init; }
    public IReadOnlyList<ParticipantAnswerDto> Answers { get; init; } = [];
}

public sealed class ParticipantAnswerDto
{
    public required string Id { get; init; }
    public string? Number { get; init; }
    public required IDictionary<string, string> Phrase { get; init; }
    public bool? IsCorrect { get; init; }
}
