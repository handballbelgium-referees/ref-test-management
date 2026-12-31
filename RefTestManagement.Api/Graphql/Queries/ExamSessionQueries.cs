using System.Data;
using System.Security.Claims;
using GreenDonut.Data;
using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using Handball.Belgium.RefTestManagement.Api.Graphql.Types;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Queries;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate.Authorization;
using HotChocolate.Resolvers;
using Microsoft.EntityFrameworkCore;
using SessionReads = Handball.Belgium.RefTestManagement.Infrastructure.Queries.ExamSessionQueries;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Queries;

[QueryType]
public static partial class ExamSessionQueries
{
    /// <summary>List sittings independently of their shared RefTest titles.</summary>
    [Authorize(Policy = Permissions.RefTests.ViewExamSessions)]
    [Authorize(Policy = Permissions.RefTests.ViewList)]
    public static async Task<ExamSessionDirectoryDto> GetExamSessionsAsync(
        RefTestManagementContext context, CancellationToken cancellationToken,
        int? first = null, string? after = null, int? last = null, string? before = null)
    {
        var paging = ExamSessionReads.Paging(first, after, last, before, includeTotalCount: true);
        var directory =
            from session in context.ExamSessions.AsNoTracking()
            join title in context.RefTestTitles on session.TitleId equals title.Id
            select new ExamSessionListItemDto
            {
                Id = session.Id,
                Name = session.Name,
                Title = title.Value,
                CreatedAtUtc = session.CreatedAtUtc,
                RosterLockedAtUtc = session.RosterLockedAtUtc
            };

        var page = await directory.OrderByDescending(row => row.CreatedAtUtc).ThenBy(row => row.Id)
            .ToPageAsync(paging, cancellationToken);
        return new ExamSessionDirectoryDto(page);
    }

    /// <summary>Get one staff-only session. This ID cannot be resolved through the public node field.</summary>
    [Authorize(Policy = Permissions.RefTests.ViewExamSession)]
    [Authorize(Policy = Permissions.RefTests.ViewList)]
    public static async Task<ExamSessionDto?> GetExamSessionAsync(
        Guid id, ExamSessionByIdDataLoader sessions, ClaimsPrincipal user,
        [Service] Microsoft.AspNetCore.Authorization.IAuthorizationService authorization,
        IResolverContext context, CancellationToken cancellationToken)
    {
        // Resolve access before constructing projections. Aliases, fragments and directives
        // cannot cause a list-only caller to load protected scores or result aggregates.
        var results = await authorization.AuthorizeAsync(user, null, RefTestType.ViewDetailsPolicy);
        var questions = await authorization.AuthorizeAsync(user, null, Permissions.RefTests.ViewDetailQuestions);
        var session = await sessions.LoadAsync(id, cancellationToken);
        if (session is null)
            return null;

        // Settings are one immutable JSON value in storage. Only authorized callers get the
        // question lists in their DTO, and their fields have the same policy on the schema.
        var includeQuestions = questions.Succeeded &&
            await context.DataLoader<StaffFeatureByIdDataLoader>().LoadAsync(
                SettingId.FeatureStaffQuestionReview, cancellationToken) is { ErrorCode: null };
        var settings = session.Settings;
        var defaults = settings.Schedule is { } stored ? StaffScheduleDto.From(stored)
            : StaffScheduleDto.From(RefTestSchedulePolicy.Legacy(session.CreatedAtUtc, settings.ScheduledAt,
                settings.SendAutomatedInvitations,
                (context.Services.GetService<RefTestExpirationConfiguration>() ?? new()).ExpirationIfNotStarted));
        return new ExamSessionDto(session.Id, session.Name, session.TitleId, session.Title,
            session.CreatedAtUtc, session.RosterLockedAtUtc, session.Version,
            new ExamSessionSettingsDto(settings.NumberOfQuestions, settings.MaxTimeInMinutes,
                settings.Selection, settings.SendAutomatedInvitations, settings.SendAutomatedResults,
                settings.ScheduledAt, defaults, StaffScoringPolicyDto.From(settings.ScoringPolicy),
                includeQuestions ? settings.SpecificQuestionNumbers : null,
                includeQuestions ? settings.SharedQuestionIds : null),
            results.Succeeded) { PublicationRevision = session.PublicationRevision };
    }
}

public sealed record ExamSessionHeader(Guid Id, string Name, Guid TitleId, string Title,
    DateTime CreatedAtUtc, DateTime? RosterLockedAtUtc, long Version, ExamSessionSettings Settings, long PublicationRevision);

public readonly record struct RosterPageKey(Guid SessionId, bool IncludeResults, PagingArguments Paging,
    StaffScheduleDto Defaults, TimeSpan LegacyValidity);

public static class ExamSessionReads
{
    internal static PagingArguments Paging(int? first, string? after, int? last, string? before,
        bool includeTotalCount = false)
    {
        if (first is < 1 or > 100 || last is < 1 or > 100 || (first != null && last != null))
            throw new GraphQLException("Specify either first or last, between 1 and 100.");

        return new PagingArguments(first ?? (last == null ? 20 : null), after, last, before, includeTotalCount);
    }

    [DataLoader]
    public static async Task<IReadOnlyDictionary<Guid, ExamSessionHeader>> GetExamSessionById(
        IReadOnlyList<Guid> ids, IDbContextFactory<RefTestManagementContext> factory,
        CancellationToken cancellationToken)
    {
        await using var context = await factory.CreateDbContextAsync(cancellationToken);
        var headers =
            from session in context.ExamSessions.AsNoTracking()
            join title in context.RefTestTitles on session.TitleId equals title.Id
            where ids.Contains(session.Id)
            select new ExamSessionHeader(session.Id, session.Name, session.TitleId, title.Value,
                session.CreatedAtUtc, session.RosterLockedAtUtc, session.Version, session.Settings, session.PublicationRevision);
        return await headers.ToDictionaryAsync(header => header.Id, cancellationToken);
    }

    [DataLoader]
    public static async Task<IReadOnlyDictionary<RosterPageKey, ExamSessionRosterDto>> GetExamSessionRosterByKey(
        IReadOnlyList<RosterPageKey> keys, IDbContextFactory<RefTestManagementContext> factory,
        CancellationToken cancellationToken)
    {
        await using var context = await factory.CreateDbContextAsync(cancellationToken);
        var pages = new Dictionary<RosterPageKey, ExamSessionRosterDto>();
        // Roster is reachable only from the single-session root. Coalesce aliased pages of
        // that session under the same authorization decision, transaction and aggregate.
        foreach (var group in keys.GroupBy(key => (key.SessionId, key.IncludeResults)))
        {
            var (sessionId, includeResults) = group.Key;
            var strategy = context.Database.CreateExecutionStrategy();
            await strategy.ExecuteAsync(cancellationToken, async ct =>
            {
                // A concurrent start, erasure or retry must be reflected in both the current
                // page and the full-session counts, or in neither until the next request.
                await using var transaction = await context.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
                var summary = await SessionReads.Summary(context, sessionId, includeResults).SingleOrDefaultAsync(ct)
                    ?? new ExamSessionSummary { GradedCount = 0, WithdrawnCount = 0, AnonymizedCount = 0 };
                var roster = SessionReads.Roster(context, sessionId, includeResults);
                foreach (var key in group)
                {
                    var page = await roster.ToPageAsync(key.Paging, ct);
                    // Compare the same snapshot used for roster counts. Excluded and uncreated
                    // entries have no visible attempt and therefore no override indicator.
                    foreach (var row in page.Items)
                        if (row.Schedule != null)
                            row.IsScheduleOverride = StaffScheduleDto.From(row.Schedule, key.LegacyValidity) != key.Defaults;
                    pages[key] = new ExamSessionRosterDto(page, summary);
                }
                await transaction.CommitAsync(ct);
            });
        }
        return pages;
    }
}
