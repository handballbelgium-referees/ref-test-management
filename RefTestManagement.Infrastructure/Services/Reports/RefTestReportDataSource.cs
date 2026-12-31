using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Services;

public sealed class RefTestReportDataSource(RefTestManagementContext context, TimeProvider? clock = null) : IRefTestReportDataSource
{
    public async Task<IReadOnlyList<RefTestReportSnapshot>> GetAsync(
        IReadOnlyCollection<Guid> refTestIds,
        CancellationToken cancellationToken)
    {
        // A worker can already have an older copy tracked when consent is withdrawn.
        var refTests = await context.RefTests.AsNoTracking()
            .Include(refTest => refTest.Title)
            .Where(refTest => refTestIds.Contains(refTest.Id) && !refTest.IsAnonymized &&
                (refTest.ExamSessionEntryId == null || context.ExamSessionEntries.Any(entry =>
                    entry.Id == refTest.ExamSessionEntryId && entry.Disposition == ExamEntryDisposition.Active && entry.Failure == null)))
            .OrderBy(refTest => refTest.LastName)
            .Select(t => new
            {
                Attempt = t,
                Binding = (from entry in context.ExamSessionEntries
                           join session in context.ExamSessions on entry.SessionId equals session.Id
                           where entry.Id == t.ExamSessionEntryId
                           select new { session.PublicationCycle, session.PublicationClosedAtUtc }).FirstOrDefault()
            })
            .ToListAsync(cancellationToken);

        var now = (clock ?? TimeProvider.System).GetUtcNow().UtcDateTime;
        return refTests.Select(row =>
        {
            var refTest = row.Attempt;
            var visible = ResultDeliveryPolicy.Visible(refTest, row.Binding?.PublicationCycle,
                row.Binding?.PublicationClosedAtUtc <= now, now);
            return new RefTestReportSnapshot(
                refTest.Id, refTest.Title?.Value ?? "Unknown", refTest.FirstName, refTest.LastName,
                refTest.StartedAt, refTest.CompletedAt, refTest.QuestionScore, refTest.QuestionTotal,
                refTest.AnswerScore, refTest.AnswerTotal, refTest.Percentage, refTest.Language,
                refTest.Duration, refTest.Status, refTest.ScoringPolicy, refTest.Passed,
                refTest.CompletionId, visible != PublicationContent.None);
        }).ToArray();
    }
}
