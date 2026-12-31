using Handball.Belgium.RefTestManagement.Domain.ExamSessions;

namespace Handball.Belgium.RefTestManagement.Application.ExamSessions;

/// <summary>Only committed, non-identifying outcomes cross the submission boundary.</summary>
public sealed record ExamSessionCreationOutcome(
    Guid SessionId, long CommittedVersion, IReadOnlyList<ExamSessionOutcome> Rows, bool Replayed)
{
    public int Accepted => Rows.Count(row => row.Failure == null);
}

public enum ExamSessionSubmissionError
{
    Invalid,
    Locked,
    Conflict,
    RetryUnavailable,
    InvalidSchedule,
    WindowClosed
}

/// <summary>Safe to map to a localized error code without reflecting submitted details.</summary>
public sealed class ExamSessionSubmissionException(ExamSessionSubmissionError error) : Exception(error.ToString())
{
    public ExamSessionSubmissionError Error { get; } = error;
}
