using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure.Queries;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;

public enum StaffPublicationBlock
{
    Incomplete,
    AwaitingScore,
    AwaitingClose,
    AwaitingStaff,
    AwaitingStartDeadlines,
    AwaitingSubmissions,
    AwaitingProcessing,
    InvalidState
}

[GraphQLName("StaffPublicationPolicy")]
public sealed record StaffPublicationPolicyDto(PublicationMode Score, PublicationMode Review,
    PublicationOrigin Origin, DateTime FrozenAtUtc, int Revision)
{
    internal static StaffPublicationPolicyDto From(PublicationPolicy policy) =>
        new(policy.Rules.Score, policy.Rules.Review, policy.Origin, policy.FrozenAtUtc, policy.Revision);
}

/// <summary>Actual releases only. Passing a deadline must never appear to be a committed release.</summary>
[GraphQLName("StaffRefTestPublication")]
public sealed record StaffRefTestPublicationDto(StaffPublicationPolicyDto Policy, Guid? ExamSessionId,
    long? Cycle, DateTime? ClosedAtUtc, DateTime? NextCheckUtc, bool AnswerKeyExposed,
    DateTime? ScorePublishedAtUtc, DateTime? ReviewPublishedAtUtc,
    PublicationTrigger? ScoreTrigger, PublicationTrigger? ReviewTrigger, long? ScoreCycle, long? ReviewCycle,
    StaffPublicationBlock? ScoreBlock, StaffPublicationBlock? ReviewBlock, bool NeedsReview)
{
    internal static StaffRefTestPublicationDto? From(AttemptPublicationRead row, DateTime nowUtc)
    {
        if (row.Policy is not { } policy || policy.InSession != row.SessionId.HasValue)
            return null;

        var result = new StaffRefTestPublicationDto(StaffPublicationPolicyDto.From(policy), row.SessionId, row.Cycle,
            row.ClosedAtUtc, row.NextCheckUtc, row.AnswerKeyExposed, null, null, null, null, null, null,
            StaffPublicationBlock.InvalidState, StaffPublicationBlock.InvalidState, row.NeedsReview);
        if (row.Status != RefTestStatus.Completed)
            return result with { ScoreBlock = StaffPublicationBlock.Incomplete, ReviewBlock = StaffPublicationBlock.Incomplete };
        if (row.PublicationKey is not { } key || row.CompletedAt == null ||
            (row.CompletionId == null && row.ScoreTrigger != PublicationTrigger.Adoption))
            return result;

        static PublicationStamp? Stamp(DateTime? at, PublicationTrigger? trigger, long? cycle) =>
            at == null && trigger == null && cycle == null ? null : new(at ?? default, trigger ?? default, cycle);
        var state = new PublicationState(key, Stamp(row.ScoreAt, row.ScoreTrigger, row.ScoreCycle),
            Stamp(row.ReviewAt, row.ReviewTrigger, row.ReviewCycle));
        var closed = row.ClosedAtUtc.HasValue;
        if (!state.IsValidFor(row.CompletionId ?? key, policy) ||
            PublicationDecision.ReadContent(policy, state, key, true, row.Cycle, closed, nowUtc) != state.Content)
            return result;

        StaffPublicationBlock Pending(PublicationMode mode) => mode switch
        {
            PublicationMode.Manual => StaffPublicationBlock.AwaitingStaff,
            PublicationMode.SessionClose when !closed => StaffPublicationBlock.AwaitingClose,
            _ => StaffPublicationBlock.AwaitingProcessing
        };
        return result with
        {
            ScorePublishedAtUtc = row.ScoreAt,
            ReviewPublishedAtUtc = row.ReviewAt,
            ScoreTrigger = row.ScoreTrigger,
            ReviewTrigger = row.ReviewTrigger,
            ScoreCycle = row.ScoreCycle,
            ReviewCycle = row.ReviewCycle,
            ScoreBlock = row.ScoreAt == null ? Pending(policy.Rules.Score) : null,
            ReviewBlock = row.ReviewAt != null ? null :
                row.ScoreAt == null ? StaffPublicationBlock.AwaitingScore :
                policy.InSession && !closed ? StaffPublicationBlock.AwaitingClose : Pending(policy.Rules.Review)
        };
    }
}

/// <summary>Only aggregate counts across active attempts. Anonymized and excluded rows never enter the read.</summary>
[GraphQLName("StaffSessionPublication")]
public sealed record StaffSessionPublicationDto(StaffPublicationPolicyDto Policy, long Cycle, DateTime? ClosedAtUtc,
    DateTime? NextCheckUtc, DateTime LatestStartBeforeUtc, bool AnswerKeyExposed, int RunningCount,
    int CompletedCount, int ScoresPublished, int ReviewsPublished, int NeedsReviewCount, StaffPublicationBlock? CloseBlock)
{
    internal static StaffSessionPublicationDto? From(ExamSession session, AttemptPublicationRead[] rows,
        DateTime defaultDeadline, TimeSpan validity, DateTime nowUtc)
    {
        if (session.Settings.PublicationPolicy is not { } policy)
            return null;

        var window = SessionPublicationWindow.Calculate(defaultDeadline, rows.Select(row =>
            new SessionPublicationAttempt(RefTestWindow.From(row.CreatedAt, row.ScheduledAt,
                row.StartBeforeUtc, null, validity).StartBeforeUtc, row.Status)));
        var completed = rows.Where(row => row.Status == RefTestStatus.Completed)
            .Select(row => StaffRefTestPublicationDto.From(row, nowUtc)).ToArray();
        return new(StaffPublicationPolicyDto.From(policy), session.PublicationCycle, session.PublicationClosedAtUtc,
            session.NextPublicationCheckUtc, window.LatestStartBeforeUtc, session.AnswerKeyExposed,
            rows.Count(row => row.Status == RefTestStatus.InProgress), completed.Length,
            completed.Count(item => item?.ScorePublishedAtUtc != null),
            completed.Count(item => item?.ReviewPublishedAtUtc != null), rows.Count(row => row.NeedsReview),
            session.PublicationClosedAtUtc.HasValue ? null :
            nowUtc < window.LatestStartBeforeUtc ? StaffPublicationBlock.AwaitingStartDeadlines :
            window.HasRunningAttempts ? StaffPublicationBlock.AwaitingSubmissions : StaffPublicationBlock.AwaitingProcessing);
    }
}
