using System.Text.Json.Serialization;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Domain.ExamSessions;

public enum ExamQuestionSelection
{
    SharedRandom,
    Fixed,
    RandomPerParticipant
}

/// <summary>
/// Immutable defaults captured at confirmation. Shared draws must survive later additions
/// and retries, while an individual draw belongs only to its RefTest.
/// </summary>
public sealed class ExamSessionSettings
{
    public ExamSessionSettings(
        int numberOfQuestions,
        int maxTimeInMinutes,
        ExamQuestionSelection selection,
        IReadOnlyList<string> specificQuestionNumbers,
        IReadOnlyList<string> sharedQuestionIds,
        bool sendAutomatedInvitations,
        bool sendAutomatedResults,
        DateTime? scheduledAt,
        RefTestSchedule? schedule = null,
        long? scheduleRevision = null,
        ScoringPolicy? scoringPolicy = null,
        PublicationPolicy? publicationPolicy = null)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(numberOfQuestions, 1);
        ArgumentOutOfRangeException.ThrowIfGreaterThan(numberOfQuestions, 200);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maxTimeInMinutes);
        if (!Enum.IsDefined(selection))
            throw new ArgumentOutOfRangeException(nameof(selection));

        NumberOfQuestions = numberOfQuestions;
        MaxTimeInMinutes = maxTimeInMinutes;
        Selection = selection;
        SpecificQuestionNumbers = Snapshot(specificQuestionNumbers,
            selection == ExamQuestionSelection.Fixed ? numberOfQuestions : 0);
        SharedQuestionIds = Snapshot(sharedQuestionIds,
            selection == ExamQuestionSelection.RandomPerParticipant ? 0 : numberOfQuestions);
        SendAutomatedInvitations = sendAutomatedInvitations;
        SendAutomatedResults = sendAutomatedResults;
        if (scheduleRevision is <= 0 || (schedule is null && scheduleRevision.HasValue))
            throw new ArgumentOutOfRangeException(nameof(scheduleRevision));
        if (schedule is not null && ((scheduledAt.HasValue && scheduledAt != schedule.OpensAtUtc)
            || sendAutomatedInvitations != (schedule.Mode != InvitationMode.Disabled)))
            throw new ArgumentException("Session defaults conflict with the schedule.", nameof(schedule));

        ScheduledAt = schedule?.OpensAtUtc ?? scheduledAt;
        Schedule = schedule;
        ScoringPolicy = scoringPolicy;
        if (publicationPolicy is { InSession: false })
            throw new ArgumentException("Expected a session publication policy.", nameof(publicationPolicy));
        PublicationPolicy = publicationPolicy;
        ScheduleRevision = schedule is null ? null : scheduleRevision ?? 1;
    }

    public int NumberOfQuestions { get; }
    public int MaxTimeInMinutes { get; }
    public ExamQuestionSelection Selection { get; }
    public IReadOnlyList<string> SpecificQuestionNumbers { get; }
    public IReadOnlyList<string> SharedQuestionIds { get; }
    public bool SendAutomatedInvitations { get; }
    public bool SendAutomatedResults { get; }
    public DateTime? ScheduledAt { get; }

    // Older settings JSON has neither field. Keep that shape until staff apply a schedule.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RefTestSchedule? Schedule { get; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? ScheduleRevision { get; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ScoringPolicy? ScoringPolicy { get; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PublicationPolicy? PublicationPolicy { get; }

    internal ExamSessionSettings WithPublicationPolicy(PublicationPolicy policy) =>
        new(NumberOfQuestions, MaxTimeInMinutes, Selection, SpecificQuestionNumbers, SharedQuestionIds,
            SendAutomatedInvitations, SendAutomatedResults, ScheduledAt, Schedule, ScheduleRevision, ScoringPolicy, policy);

    internal ExamSessionSettings WithScoringPolicy(ScoringPolicy policy) =>
        new(NumberOfQuestions, MaxTimeInMinutes, Selection, SpecificQuestionNumbers, SharedQuestionIds,
            SendAutomatedInvitations, SendAutomatedResults, ScheduledAt, Schedule, ScheduleRevision, policy, PublicationPolicy);

    internal ExamSessionSettings WithSchedule(RefTestSchedule schedule) =>
        new(NumberOfQuestions, MaxTimeInMinutes, Selection, SpecificQuestionNumbers, SharedQuestionIds,
            schedule.Mode != InvitationMode.Disabled, SendAutomatedResults, schedule.OpensAtUtc, schedule,
            Schedule?.HasSameTiming(schedule) == true ? ScheduleRevision : checked((ScheduleRevision ?? 0) + 1),
            ScoringPolicy, PublicationPolicy);

    private static IReadOnlyList<string> Snapshot(IReadOnlyList<string> values, int count)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count != count || values.Any(string.IsNullOrWhiteSpace)
            || values.Distinct(StringComparer.Ordinal).Count() != count)
            throw new ArgumentException("The selected questions do not match the selection mode and count.", nameof(values));

        return Array.AsReadOnly(values.ToArray());
    }
}
