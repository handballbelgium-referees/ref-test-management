using GreenDonut.Data;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Infrastructure.Queries;
using HotChocolate.Types.Pagination;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;

/// <summary>Directory items have no path to a roster, settings or results.</summary>
public sealed class ExamSessionListItemDto
{
    public Guid Id { get; init; }
    public required string Name { get; init; }
    public required string Title { get; init; }
    public DateTime CreatedAtUtc { get; init; }
    public DateTime? RosterLockedAtUtc { get; init; }
}

public sealed record ExamSessionDto(
    Guid Id, string Name, Guid TitleId, string Title, DateTime CreatedAtUtc, DateTime? RosterLockedAtUtc,
    long Version, ExamSessionSettingsDto Settings, bool CanViewResults)
{
    internal long PublicationRevision { get; init; }
}

public sealed record ExamSessionSettingsDto(
    int NumberOfQuestions, int MaxTimeInMinutes, ExamQuestionSelection Selection,
    bool SendAutomatedInvitations, bool SendAutomatedResults, DateTime? ScheduledAt,
    StaffScheduleDto Schedule, StaffScoringPolicyDto? ScoringPolicy,
    IReadOnlyList<string>? SpecificQuestionNumbers, IReadOnlyList<string>? SharedQuestionIds);

/// <summary>Only the public ordering keys participate in the database cursor.</summary>
public abstract class ExamSessionPage<T>(Page<T> page, int totalCount)
{
    public IReadOnlyList<T> Nodes => page.Items;
    public IReadOnlyList<Edge<T>> Edges => page.Entries.Select(e => new Edge<T>(e.Item, page.CreateCursor(e))).ToArray();
    public int TotalCount => totalCount;
    public ConnectionPageInfo PageInfo => new(page.HasNextPage, page.HasPreviousPage,
        page.Count == 0 ? null : page.CreateCursor(page.Entries[0]),
        page.Count == 0 ? null : page.CreateCursor(page.Entries[^1]));
}

public sealed class ExamSessionDirectoryDto(Page<ExamSessionListItemDto> page)
    : ExamSessionPage<ExamSessionListItemDto>(page, page.TotalCount ?? page.Count);

public sealed class ExamSessionRosterDto(Page<ExamSessionRosterEntry> page, ExamSessionSummary summary)
    : ExamSessionPage<ExamSessionRosterEntry>(page, summary.RosterCount)
{
    public ExamSessionSummary Summary => summary;
}
