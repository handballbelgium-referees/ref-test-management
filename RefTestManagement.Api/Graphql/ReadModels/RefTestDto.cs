using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Queries;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;

/// <summary>Effective schedule only. The stored invitation credential never leaves the server.</summary>
[GraphQLName("StaffSchedule")]
public sealed record StaffScheduleDto(InvitationMode Mode, DateTime? InvitationAtUtc,
    DateTime OpensAtUtc, DateTime StartBeforeUtc, string TimeZoneId, long? ValiditySeconds)
{
    public static StaffScheduleDto From(RefTestSchedule schedule) =>
        new(schedule.Mode, schedule.InvitationAtUtc, schedule.OpensAtUtc, schedule.StartBeforeUtc,
            schedule.TimeZoneId, schedule.ValiditySeconds);

    public static StaffScheduleDto From(LegacySchedule schedule) =>
        new(schedule.Mode, schedule.InvitationAtUtc, schedule.OpensAtUtc, schedule.StartBeforeUtc, schedule.TimeZoneId, null);

    internal static StaffScheduleDto From(AttemptScheduleRead row, TimeSpan validity)
    {
        // Historical attempts retain the exact creation/approval anchor used by expiration.
        // A read must never round or upgrade that legacy deadline.
        var window = RefTestWindow.From(row.CreatedAt, row.ScheduledAt, row.StartBeforeUtc, row.TimeZoneId, validity);
        var mode = row.Mode ?? (!row.Automatic ? InvitationMode.Disabled
            : row.ScheduledAt.HasValue ? InvitationMode.AtOpening : InvitationMode.AsSoonAsEligible);
        return new StaffScheduleDto(mode, mode == InvitationMode.AtOpening ? window.OpensAtUtc : row.InvitationAtUtc,
            window.OpensAtUtc, window.StartBeforeUtc, window.TimeZoneId, row.ValiditySeconds);
    }
}

public sealed class RefTestDto
{
    public Guid Id { get; init; }
    public long Version { get; init; }
    // Null on list, mutation and subscription projections. Only a detail read may resolve publication.
    internal bool? PublicationInSession { get; init; }

    public RefTestTitleDto? Title { get; init; }

    public required string FirstName { get; init; }
    public required string LastName { get; init; }
    public required string FullName { get; init; }

    public required string Email { get; init; }
    /// <summary>Whether the current record allows an identity edit, subject to staff permissions.</summary>
    public bool CanEditParticipantDetails { get; init; }
    /// <summary>Transient response to a successful details mutation. Null on reads and other operations.</summary>
    public RecipientCorrectionOutcome? RecipientCorrectionOutcome { get; init; }
    /// <summary>Plaintext token, available only in the response that issues or rotates it.</summary>
    public string? Token { get; init; }

    public bool SendInvitationsAutomatically { get; init; }
    public bool InvitationSent { get; init; }

    public int NumberOfQuestions { get; init; }
    public int MaxTimeInMinutes { get; init; }

    public IReadOnlyList<string> QuestionIds { get; init; } = [];
    public int QuestionTotal { get; init; }

    public DateTime CreatedAt { get; init; }
    public DateTime? StartedAt { get; init; }
    public DateTime? CompletedAt { get; init; }

    public RefTestStatus Status { get; init; }

    public int? CurrentQuestionIndex { get; init; }

    public int? QuestionScore { get; init; }
    public int? AnswerScore { get; init; }
    public int? AnswerTotal { get; init; }
    public double? Percentage { get; init; }

    public IReadOnlyList<string> SelectedAnswerIds { get; init; } = [];
    public IReadOnlyList<string> WrongQuestionIds { get; init; } = [];
    public IReadOnlyList<string> WrongAnswerIds { get; init; } = [];

    public bool SendResultsAutomatically { get; init; }
    public bool ResultsSent { get; init; }

    public string? Language { get; init; }

    public TimeSpan? Duration { get; init; }

    public string? RejectionReason { get; init; }

    public DateTime? ScheduledAt { get; init; }

    public bool IsAnonymized { get; init; }
    public DateTime? AnonymizedAt { get; init; }
}
