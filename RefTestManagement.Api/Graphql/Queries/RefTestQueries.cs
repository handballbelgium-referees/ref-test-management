using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;
using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Api.Graphql.Types;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Handball.Belgium.RefTestManagement.Infrastructure.Queries;
using Handball.Belgium.RefTestManagement.Infrastructure.Services;
using Handball.Belgium.RefTestManagement.Security;
using HotChocolate.Authorization;
using HotChocolate.Caching;
using HotChocolate.Data.Sorting;
using Microsoft.EntityFrameworkCore;
using System.Linq.Expressions;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Queries;

/// <summary>
/// RefTest queries
/// </summary>
[QueryType]
public static partial class RefTestQueries
{
    /// <summary>Read one public translation, optionally pinned to an already published edition.</summary>
    [CacheControl(MaxAge = 0, Scope = CacheControlScope.Private)]
    public static async Task<PrivacyNoticeDto?> GetPrivacyNoticeAsync(
        RefTestManagementContext context, [Service] IHttpContextAccessor http,
        CancellationToken cancellationToken, string? revision = null, string? language = null,
        [Service] TimeProvider? timeProvider = null)
    {
        SettingsQueries.PreventCaching(http);
        language ??= "en";
        if (language is not ("en" or "nl" or "fr" or "de")) return null;

        Guid? edition = null;
        if (revision != null)
        {
            if (revision.Length is not (32 or 36) ||
                !Guid.TryParseExact(revision, revision.Length == 32 ? "N" : "D", out var id))
                return null;
            edition = id;
        }

        try
        {
            var result = await PrivacyNoticeArchive.LoadAsync(context, edition, cancellationToken, timeProvider);
            if (result == null) return null;
            var content = result.Content;
            return new PrivacyNoticeDto(content.ControllerName, content.ControllerAddress, content.ContactEmail,
                content.NoticeVersion, content.EffectiveDate, content.RetentionYears, result.Edition.Id.ToString("D"),
                result.Current.Id.ToString("D"), result.Edition.Id != result.Current.Id, 1, result.NowUtc,
                result.RefreshAtUtc, content.Translations.Single(t => t.Language == language));
        }
        catch (Exception) when (!cancellationToken.IsCancellationRequested)
        {
            // Neither invalid archive contents nor database diagnostics belong on the public endpoint.
            return null;
        }
    }

    /// <summary>
    /// Get a RefTest by invitation or session token
    /// </summary>
    /// <param name="token">The participant credential for the RefTest to retrieve.</param>
    /// <param name="context">The database context for accessing RefTests and related entities.</param>
    /// <param name="configuration">The configuration for RefTest expiration.</param>
    /// <param name="sessionTokenService">Protects and resolves participant session credentials.</param>
    /// <param name="jobEnqueueService">Service for enqueuing and canceling job notifications.</param>
    /// <param name="cancellationToken">Token for cancellation of the operation.</param>
    /// <param name="timeProvider">Server clock shared with start and expiration processing.</param>
    /// <returns>The participant RefTest if found and valid; otherwise, throws an exception.</returns>
    /// <exception cref="RefTestNotFoundException"></exception>
    /// <exception cref="InvalidRefTestStatusException"></exception>
    /// <exception cref="RefTestExpiredException"></exception>
    [Error<RefTestNotFoundException>]
    [Error<InvalidRefTestStatusException>]
    [Error<RefTestExpiredException>]
    [CacheControl(MaxAge = 0, Scope = CacheControlScope.Private)]
    public static async Task<ParticipantRefTestDto?> GetRefTestByTokenAsync(
        string token,
        RefTestManagementContext context,
        [Service] RefTestExpirationConfiguration configuration,
        [Service] IRefTestSessionTokenService sessionTokenService,
        [Service] IJobEnqueueService jobEnqueueService,
        CancellationToken cancellationToken,
        [Service] TimeProvider? timeProvider = null)
    {
        if (!RefTest.IsValidTokenFormat(token) && !RefTestSessionTokenService.HasSessionTokenFormat(token))
            throw new RefTestNotFoundException();

        var refTest = await context.RefTests
            .AsNoTracking()
            .FindByParticipantCredentialAsync(token, sessionTokenService, cancellationToken);

        if (refTest is null)
            throw new RefTestNotFoundException();

        refTest.EnsureParticipantAccess();
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime;

        if (!refTest.IsExpired(configuration.ExpirationIfNotStarted, now))
            return await refTest.ToParticipantDtoAsync(now, configuration.ExpirationIfNotStarted, context, cancellationToken);

        // Enqueue a specific job to handle this expired test
        var action = refTest.Status == RefTestStatus.InProgress
            ? RefTestExpirationAction.AutoComplete
            : RefTestExpirationAction.MarkAsExpired;

        // Anyone holding an expired token can repeat this query, so enqueue at most one live job.
        var alreadyQueued = await context.Jobs.AnyAsync(
            job => job.RefTestId == refTest.Id
                   && job.JobType == JobType.RefTestExpiration
                   && (job.Status == JobStatus.Pending || job.Status == JobStatus.Processing),
            cancellationToken);
        if (!alreadyQueued)
        {
            await jobEnqueueService.EnqueueRefTestExpirationAsync(
                new RefTestExpirationPayload(refTest.Id, action),
                cancellationToken: cancellationToken);
        }

        throw new RefTestExpiredException();
    }

    /// <summary>
    /// Get all RefTest titles
    /// </summary>
    /// <param name="context">The database context for accessing RefTest titles and related entities.</param>
    /// <param name="sorting">Current client sort order.</param>
    /// <param name="features">Live staff lookup restrictions.</param>
    /// <param name="cancellationToken">Request cancellation.</param>
    /// <returns>A list of RefTestTitleDto objects.</returns>
    [Authorize(Policy = Permissions.RefTests.ViewTitles)]
    [UsePaging]
    [UseProjection]
    [UseFiltering<RefTestTitleFilterType>]
    [UseSorting<RefTestTitleSortType>]
    public static async Task<IQueryable<RefTestTitleDto>> GetRefTestTitles(RefTestManagementContext context,
        ISortingContext sorting, [Service] FeatureAccess features, CancellationToken cancellationToken)
    {
        await MutationErrorHandling.RequireFeaturesAsync(features, 1, cancellationToken, SettingId.FeatureSuggestTitles);
        OrderByIdAsDefaultOrTieBreaker(sorting, (RefTestTitleDto x) => x.Id);
        return context.RefTestTitles
            .AsNoTracking()
            .Select(RefTestTitleMappings.ToDto);
    }

    /// <summary>
    /// Get all RefTests
    /// </summary>
    /// <param name="context">The database context for accessing RefTests and related entities.</param>
    /// <returns>A list of RefTestDto objects.</returns>
    [Authorize(Policy = Permissions.RefTests.ViewList)]
    [UsePaging]
    [UseProjection]
    [UseFiltering<RefTestFilterType>]
    [UseSorting<RefTestSortType>]
    public static async Task<IQueryable<RefTestDto>> GetRefTests(RefTestManagementContext context, ISortingContext sorting,
        System.Security.Claims.ClaimsPrincipal user, [Service] Microsoft.AspNetCore.Authorization.IAuthorizationService authorization)
    {
        // Protect existing numeric filters and sorts as well as direct field selection.
        var results = await authorization.AuthorizeAsync(user, null, RefTestType.ViewDetailsPolicy);
        OrderByIdAsDefaultOrTieBreaker(sorting, (RefTestDto x) => x.Id);
        return context.RefTests
            .AsNoTracking()
            .Include(x => x.Title)
            .Select(RefTestMappings.ForList(results.Succeeded));
    }

    /// <summary>
    /// Makes paging deterministic: orders by <paramref name="id"/> when the client sends no
    /// order, and adds it as a unique tie-breaker after a client order. Without it, page
    /// boundaries depend on the database's unspecified row order.
    /// </summary>
    private static void OrderByIdAsDefaultOrTieBreaker<T>(ISortingContext sorting, Expression<Func<T, Guid>> id)
        => sorting.OnAfterSortingApplied<IQueryable<T>>((sortingApplied, query) =>
            sortingApplied && query is IOrderedQueryable<T> ordered
                ? ordered.ThenBy(id)
                : query.OrderBy(id));

    /// <summary>
    /// Get a RefTest by id
    /// </summary>
    /// <param name="id">The ID of the RefTest to retrieve.</param>
    /// <param name="dataLoader">The data loader for fetching RefTest entities by ID.</param>
    /// <param name="cancellationToken">Token for cancellation of the operation.</param>
    /// <returns>The RefTestDto if found; otherwise, throws a RefTestNotFoundException.</returns>
    [Authorize(Policy = Permissions.RefTests.ViewDetail)]
    [Error<RefTestNotFoundException>]
    public static async Task<RefTestDto> GetRefTest([ID<RefTestDto>] Guid id, RefTestByIdDataLoader dataLoader,
        CancellationToken cancellationToken)
        => await dataLoader.LoadAsync(id, cancellationToken) ?? throw new RefTestNotFoundException(id);


    /// <summary>
    /// Search questions by number
    /// </summary>
    /// <param name="number">The number of the question to search for.</param>
    /// <param name="ihfRulesQuestionsService">The service for accessing IHF rules questions.</param>
    /// <param name="features">Live staff lookup restrictions.</param>
    /// <param name="cancellationToken">Token for cancellation of the operation.</param>
    /// <returns>A list of questions matching the specified number.</returns>
    [Authorize(Policy = Permissions.Questions.Search)]
    public static async Task<List<Question>> SearchQuestionsByNumber(string? number,
        [Service] IIhfRulesQuestionsService ihfRulesQuestionsService, [Service] FeatureAccess features,
        CancellationToken cancellationToken)
    {
        await MutationErrorHandling.RequireFeaturesAsync(features, 1, cancellationToken, SettingId.FeatureSearchQuestions);
        return await ihfRulesQuestionsService.SearchQuestionsByNumberAsync(number, cancellationToken);
    }

    /// <summary>
    /// Get questions by number
    /// </summary>
    /// <param name="numbers">The list of question numbers to retrieve.</param>
    /// <param name="ihfRulesQuestionsService">The service for accessing IHF rules questions.</param>
    /// <param name="features">Live staff lookup restrictions.</param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    [Authorize(Policy = Permissions.Questions.View)]
    public static async Task<List<Question>> GetQuestionsByNumber(List<string> numbers,
        [Service] IIhfRulesQuestionsService ihfRulesQuestionsService, [Service] FeatureAccess features,
        CancellationToken cancellationToken)
    {
        await MutationErrorHandling.RequireFeaturesAsync(features, 1, cancellationToken, SettingId.FeatureLookupQuestions);
        return await ihfRulesQuestionsService.GetQuestionsByNumberAsync(numbers, cancellationToken);
    }

}

public sealed record StaffScheduleRead(long Version, AttemptScheduleRead Schedule, RefTestStatus Status,
    bool IndividualScope);

public static class StaffScheduleReads
{
    /// <summary>
    /// Coalesce schedule and editability requests across a page. An active linked attempt
    /// only enters individual scope once the first start has frozen the shared defaults.
    /// </summary>
    [DataLoader]
    public static async Task<IReadOnlyDictionary<Guid, StaffScheduleRead>> GetStaffScheduleById(
        IReadOnlyList<Guid> ids, IDbContextFactory<RefTestManagementContext> factory,
        CancellationToken cancellationToken)
    {
        await using var context = await factory.CreateDbContextAsync(cancellationToken);
        var rows = context.RefTests.AsNoTracking()
            .Where(t => ids.Contains(t.Id) && !t.IsAnonymized)
            .Select(t => new
            {
                t.Id,
                t.Version,
                t.Status,
                Schedule = new AttemptScheduleRead(t.CreatedAt, t.ScheduledAt, t.StartBeforeUtc,
                    t.ScheduleTimeZoneId, t.ScheduledInvitationMode, t.InvitationAtUtc,
                    t.ScheduleValiditySeconds, t.SendInvitationsAutomatically),
                IndividualScope = t.ExamSessionEntryId == null ||
                    context.ExamSessionEntries.Any(e => e.Id == t.ExamSessionEntryId &&
                        e.Disposition == ExamEntryDisposition.Active && e.Failure == null &&
                        context.ExamSessions.Any(s => s.Id == e.SessionId && s.RosterLockedAtUtc != null))
            });
        return await rows.ToDictionaryAsync(row => row.Id, row => new StaffScheduleRead(
            row.Version, row.Schedule, row.Status, row.IndividualScope), cancellationToken);
    }
}
