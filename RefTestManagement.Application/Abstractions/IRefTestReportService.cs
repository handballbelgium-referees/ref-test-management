using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.Abstractions;

public interface IRefTestReportService
{
    /// <summary>Returns true only when every requested handoff was confirmed.</summary>
    Task<bool> SendReportAsync(List<RefTestReportData> refTests, string[] recipientEmails,
        DateTime reportCreatedAtUtc, CancellationToken cancellationToken,
        Func<CancellationToken, Task<bool>> finalDeliverabilityCheck,
        ReportFormats formats = ReportFormats.Both);
}

public record RefTestReportData(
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
    ScoringOutcome Outcome,
    string? Language,
    TimeSpan? Duration,
    int? PassingPercentage)
{
    public string VerdictKey => Outcome switch
    {
        ScoringOutcome.Passed => "scoringPassed",
        ScoringOutcome.Failed => "scoringFailed",
        ScoringOutcome.PolicyUnknown => "scoringUnknown",
        ScoringOutcome.Ungraded => "scoringUngraded",
        _ => throw new InvalidOperationException("Unsupported report verdict.")
    };
}
