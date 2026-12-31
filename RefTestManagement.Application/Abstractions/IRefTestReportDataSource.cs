using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.Abstractions;

public sealed record RefTestReportSnapshot(
    Guid RefTestId,
    string TitleName,
    string FirstName,
    string LastName,
    DateTime? StartedAt,
    DateTime? CompletedAt,
    int? QuestionScore,
    int QuestionTotal,
    int? AnswerScore,
    int? AnswerTotal,
    double? Percentage,
    string? Language,
    TimeSpan? Duration,
    RefTestStatus Status,
    ScoringPolicy? ScoringPolicy,
    bool? Passed,
    Guid? CompletionId,
    bool ScoreReleased = false)
{
    public bool CanSend => Status == RefTestStatus.Completed ? ScoreReleased :
        CompletedAt == null && Percentage == null && AnswerScore == null && QuestionScore == null &&
        AnswerTotal == null && Passed == null && CompletionId == null;

    public RefTestReportPayloadData Capture()
    {
        ScoringResults.Verify(Status == RefTestStatus.Completed, Percentage, ScoringPolicy,
            Passed, CompletionId, AnswerScore, AnswerTotal);
        return new(RefTestId, TitleName, FirstName, LastName, StartedAt, CompletedAt,
            QuestionScore, QuestionTotal, AnswerScore, AnswerTotal, Percentage, Passed, Language,
            Duration, ScoringPolicy, CompletionId, Status);
    }
}

public interface IRefTestReportDataSource
{
    Task<IReadOnlyList<RefTestReportSnapshot>> GetAsync(
        IReadOnlyCollection<Guid> refTestIds,
        CancellationToken cancellationToken);
}
