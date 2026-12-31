using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Queries;

/// <summary>Read-only session projections. All classifications precede cursor paging.</summary>
public static class ExamSessionQueries
{
    /// <summary>
    /// Detail-only projection for a batch of attempts or complete sittings. Never fetch contact
    /// information, grades, question IDs or credentials to determine publication status.
    /// </summary>
    public static IQueryable<AttemptPublicationRead> Publication(RefTestManagementContext context,
        IReadOnlyList<Guid> ids, bool bySession) =>
        from test in context.RefTests.AsNoTracking()
        join member in context.ExamSessionEntries on test.ExamSessionEntryId equals member.Id into membership
        from entry in membership.DefaultIfEmpty()
        join sitting in context.ExamSessions on entry.SessionId equals sitting.Id into sittings
        from session in sittings.DefaultIfEmpty()
        where !test.IsAnonymized && (test.ExamSessionEntryId == null ||
            entry != null && entry.Disposition == ExamEntryDisposition.Active && entry.Failure == null && session != null)
        where bySession ? session != null && ids.Contains(session.Id) : ids.Contains(test.Id)
        select new AttemptPublicationRead(
            test.Id, test.Version, test.Status, test.CreatedAt, test.ScheduledAt, test.StartBeforeUtc,
            test.CompletedAt, test.CompletionId, test.PublicationKey, test.PublicationPolicy,
            test.ScorePublishedAtUtc, test.ScorePublicationTrigger, test.ScorePublicationCycle,
            test.ReviewPublishedAtUtc, test.ReviewPublicationTrigger, test.ReviewPublicationCycle,
            test.PublicationNeedsReview, session == null ? null : session.Id,
            session == null ? null : session.PublicationCycle, session == null ? null : session.PublicationClosedAtUtc,
            session == null ? null : session.NextPublicationCheckUtc, session != null && session.AnswerKeyExposed);

    // Keep the join in one place. A missing attempt on a removed or withdrawn entry is never
    // a creation failure. If a linked test is already anonymized, always fail closed.
    private static IQueryable<ClassifiedEntry> Classify(RefTestManagementContext context, Guid sessionId) =>
        from entry in context.ExamSessionEntries.AsNoTracking()
        where entry.SessionId == sessionId
        join attempt in context.RefTests.AsNoTracking() on entry.Id equals attempt.ExamSessionEntryId into attempts
        from attempt in attempts.DefaultIfEmpty()
        select new ClassifiedEntry
        {
            Entry = entry,
            Attempt = attempt,
            Removed = entry.Disposition == ExamEntryDisposition.Removed,
            Withdrawn = entry.Disposition == ExamEntryDisposition.Withdrawn,
            Anonymized = entry.Disposition == ExamEntryDisposition.Anonymized ||
                (entry.Disposition == ExamEntryDisposition.Active && attempt != null && attempt.IsAnonymized),
            Uncreated = entry.Disposition == ExamEntryDisposition.Active && attempt == null,
            Status = entry.Disposition == ExamEntryDisposition.Active && attempt != null && !attempt.IsAnonymized
                ? attempt.Status : null
        };

    /// <summary>One aggregate row for the full historical session, including removed places.</summary>
    public static IQueryable<ExamSessionSummary> Summary(
        RefTestManagementContext context, Guid sessionId, bool includeResults) =>
        Classify(context, sessionId)
            // Read the header version in the same snapshot as the roster without another
            // round trip. A start or addition can commit after the separate header lookup.
            .Join(context.ExamSessions, row => row.Entry.SessionId, session => session.Id,
                (row, session) => new { Row = row, session.Version })
            .GroupBy(item => new { item.Row.Entry.SessionId, item.Version }, item => item.Row)
            .Select(group => new ExamSessionSummary
            {
                SessionVersion = group.Key.Version,
                ConfirmedCount = group.Count(),
                RemovedCount = group.Count(row => row.Removed),
                ExcludedCount = group.Count(row => row.Withdrawn || row.Anonymized),
                UncreatedCount = group.Count(row => row.Uncreated),
                DeliveredCount = group.Count(row => row.Status != null && row.Attempt!.InvitationSentAt != null),
                PendingApproval = group.Count(row => row.Status == RefTestStatus.PendingApproval),
                Rejected = group.Count(row => row.Status == RefTestStatus.Rejected),
                Pending = group.Count(row => row.Status == RefTestStatus.Pending),
                InProgress = group.Count(row => row.Status == RefTestStatus.InProgress),
                Completed = group.Count(row => row.Status == RefTestStatus.Completed),
                Expired = group.Count(row => row.Status == RefTestStatus.Expired),
                WithdrawnCount = includeResults ? group.Count(row => row.Withdrawn) : null,
                AnonymizedCount = includeResults ? group.Count(row => row.Anonymized) : null,
                GradedCount = includeResults
                    ? group.Count(row => row.Status == RefTestStatus.Completed && row.Attempt!.Percentage != null)
                    : null,
                // AVG skips missing percentages, retains a recorded zero and is null for no scores.
                MeanPercentage = includeResults
                    ? group.Average(row => row.Status == RefTestStatus.Completed ? row.Attempt!.Percentage : null)
                    : null
            });

    /// <summary>Project only operational data unless detail access has already been checked.</summary>
    public static IOrderedQueryable<ExamSessionRosterEntry> Roster(
        RefTestManagementContext context, Guid sessionId, bool includeResults) =>
        Classify(context, sessionId)
            .Where(row => !row.Removed)
            .Select(row => new ExamSessionRosterEntry
            {
                Id = row.Entry.Id,
                Position = row.Entry.Position,
                SubmittedAtUtc = row.Entry.SubmittedAtUtc,
                Excluded = row.Withdrawn || row.Anonymized,
                Status = row.Status,
                Version = row.Uncreated ? row.Entry.Version : null,
                Failure = row.Uncreated ? row.Entry.Failure : null,
                RetryExpiresAtUtc = row.Uncreated ? row.Entry.RetryExpiresAtUtc : null,
                RetryBlockedUntilUtc = row.Uncreated ? row.Entry.RetryBlockedUntilUtc : null,
                RefTestId = row.Status != null ? row.Attempt!.Id : null,
                InvitationSent = row.Status != null ? row.Attempt!.InvitationSentAt != null : null,
                Schedule = row.Status != null ? new AttemptScheduleRead(
                    row.Attempt!.CreatedAt, row.Attempt.ScheduledAt, row.Attempt.StartBeforeUtc,
                    row.Attempt.ScheduleTimeZoneId, row.Attempt.ScheduledInvitationMode,
                    row.Attempt.InvitationAtUtc, row.Attempt.ScheduleValiditySeconds,
                    row.Attempt.SendInvitationsAutomatically) : null,
                Name = row.Status != null ? row.Attempt!.FirstName + " " + row.Attempt.LastName : null,
                Email = row.Status != null ? row.Attempt!.Email : null,
                Percentage = includeResults && row.Status == RefTestStatus.Completed ? row.Attempt!.Percentage : null,
                QuestionScore = includeResults && row.Status == RefTestStatus.Completed ? row.Attempt!.QuestionScore : null,
                AnswerScore = includeResults && row.Status == RefTestStatus.Completed ? row.Attempt!.AnswerScore : null,
                AnswerTotal = includeResults && row.Status == RefTestStatus.Completed ? row.Attempt!.AnswerTotal : null,
                IncludeResults = includeResults,
                Policy = includeResults && row.Status == RefTestStatus.Completed ? row.Attempt!.ScoringPolicy : null,
                Passed = includeResults && row.Status == RefTestStatus.Completed ? row.Attempt!.Passed : null,
                CompletionId = includeResults && row.Status == RefTestStatus.Completed ? row.Attempt!.CompletionId : null
            })
            .OrderBy(row => row.SubmittedAtUtc).ThenBy(row => row.Position).ThenBy(row => row.Id);

    private sealed class ClassifiedEntry
    {
        public required ExamSessionEntry Entry { get; init; }
        public RefTest? Attempt { get; init; }
        public bool Removed { get; init; }
        public bool Withdrawn { get; init; }
        public bool Anonymized { get; init; }
        public bool Uncreated { get; init; }
        public RefTestStatus? Status { get; init; }
    }
}

/// <summary>Internal publication facts. Neither server key is part of the GraphQL contract.</summary>
public sealed record AttemptPublicationRead(Guid Id, long Version, RefTestStatus Status,
    DateTime CreatedAt, DateTime? ScheduledAt, DateTime? StartBeforeUtc, DateTime? CompletedAt,
    Guid? CompletionId, Guid? PublicationKey, PublicationPolicy? Policy,
    DateTime? ScoreAt, PublicationTrigger? ScoreTrigger, long? ScoreCycle,
    DateTime? ReviewAt, PublicationTrigger? ReviewTrigger, long? ReviewCycle, bool NeedsReview,
    Guid? SessionId, long? Cycle, DateTime? ClosedAtUtc, DateTime? NextCheckUtc, bool AnswerKeyExposed);

public sealed class ExamSessionSummary
{
    public long? SessionVersion { get; init; }
    public int ConfirmedCount { get; init; }
    public int RemovedCount { get; init; }
    public int RosterCount => ConfirmedCount - RemovedCount;
    public int ExcludedCount { get; init; }
    public int UncreatedCount { get; init; }
    public int DeliveredCount { get; init; }
    public int PendingApproval { get; init; }
    public int Rejected { get; init; }
    public int Pending { get; init; }
    public int InProgress { get; init; }
    public int Completed { get; init; }
    public int Expired { get; init; }
    public int? WithdrawnCount { get; init; }
    public int? AnonymizedCount { get; init; }
    public int? GradedCount { get; init; }
    public double? MeanPercentage { get; init; }
}

/// <summary>Scalar-only projection shared by the staff list, individual detail and session roster.</summary>
public sealed record AttemptScheduleRead(DateTime CreatedAt, DateTime? ScheduledAt, DateTime? StartBeforeUtc,
    string? TimeZoneId, InvitationMode? Mode, DateTime? InvitationAtUtc, long? ValiditySeconds, bool Automatic);

public sealed class ExamSessionRosterEntry
{
    public Guid Id { get; init; }
    public int Position { get; init; }
    public DateTime SubmittedAtUtc { get; init; }
    public long? Version { get; init; }
    public bool Excluded { get; init; }
    public RefTestStatus? Status { get; init; }
    public ExamEntryFailure? Failure { get; init; }
    public DateTime? RetryExpiresAtUtc { get; init; }
    public DateTime? RetryBlockedUntilUtc { get; init; }
    public Guid? RefTestId { get; init; }
    public bool? InvitationSent { get; init; }
    public AttemptScheduleRead? Schedule { get; init; }
    public bool? IsScheduleOverride { get; set; }
    public string? Name { get; init; }
    public string? Email { get; init; }
    public int? QuestionScore { get; init; }
    public int? AnswerScore { get; init; }
    public int? AnswerTotal { get; init; }
    public double? Percentage { get; init; }

    // Keep the JSON conversion and consistency check outside SQL on the bounded, authorized page.
    // The prospective session defaults never supply a missing historical threshold.
    internal bool IncludeResults { get; init; }
    internal ScoringPolicy? Policy { get; init; }
    internal bool? Passed { get; init; }
    internal Guid? CompletionId { get; init; }
    public ScoringOutcome? ScoringOutcome => IncludeResults && Status.HasValue
        ? ScoringResults.Verify(Status == RefTestStatus.Completed, Percentage, Policy, Passed, CompletionId, AnswerScore, AnswerTotal)
        : null;
    public int? PassingPercentage => ScoringOutcome.HasValue ? Policy?.Rules.PassingPercentage : null;
}
