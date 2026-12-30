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
        DateTime? scheduledAt)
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
        ScheduledAt = scheduledAt;
    }

    public int NumberOfQuestions { get; }
    public int MaxTimeInMinutes { get; }
    public ExamQuestionSelection Selection { get; }
    public IReadOnlyList<string> SpecificQuestionNumbers { get; }
    public IReadOnlyList<string> SharedQuestionIds { get; }
    public bool SendAutomatedInvitations { get; }
    public bool SendAutomatedResults { get; }
    public DateTime? ScheduledAt { get; }

    private static IReadOnlyList<string> Snapshot(IReadOnlyList<string> values, int count)
    {
        ArgumentNullException.ThrowIfNull(values);
        if (values.Count != count || values.Any(string.IsNullOrWhiteSpace)
            || values.Distinct(StringComparer.Ordinal).Count() != count)
            throw new ArgumentException("The selected questions do not match the selection mode and count.", nameof(values));

        return Array.AsReadOnly(values.ToArray());
    }
}
