using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;
using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using Handball.Belgium.RefTestManagement.Api.Graphql.Types;
using Handball.Belgium.RefTestManagement.Application.Configurations;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Infrastructure;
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
    /// <summary>
    /// Gets the public privacy notice details for test participants.
    /// </summary>
    [CacheControl(MaxAge = 3600)]
    public static PrivacyNoticeDto GetPrivacyNotice([Service] PrivacyConfiguration privacyConfiguration)
        => new(
            privacyConfiguration.ControllerName,
            privacyConfiguration.ControllerAddress,
            privacyConfiguration.ContactEmail,
            privacyConfiguration.NoticeVersion,
            privacyConfiguration.NoticeEffectiveDate,
            privacyConfiguration.RetentionYears);

    /// <summary>
    /// Get a RefTest by invitation or session token
    /// </summary>
    /// <param name="token">The participant credential for the RefTest to retrieve.</param>
    /// <param name="context">The database context for accessing RefTests and related entities.</param>
    /// <param name="configuration">The configuration for RefTest expiration.</param>
    /// <param name="sessionTokenService">Protects and resolves participant session credentials.</param>
    /// <param name="jobEnqueueService">Service for enqueuing and canceling job notifications.</param>
    /// <param name="cancellationToken">Token for cancellation of the operation.</param>
    /// <param name="timeProvider">UTC clock for the pending and active windows.</param>
    /// <returns>The participant RefTest if found and valid; otherwise, throws an exception.</returns>
    /// <exception cref="RefTestNotFoundException"></exception>
    /// <exception cref="InvalidRefTestStatusException"></exception>
    /// <exception cref="RefTestExpiredException"></exception>
    [Error<RefTestNotFoundException>]
    [Error<InvalidRefTestStatusException>]
    [Error<RefTestExpiredException>]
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

        if (refTest.IsAnonymized)
            throw new InvalidRefTestStatusException("This RefTest's consent has been withdrawn");

        if (refTest.PendingSubmissionId is { } submissionId)
        {
            var active = await context.Jobs.AnyAsync(j => j.Id == submissionId &&
                (j.Status == Domain.Jobs.JobStatus.Processing || j.Status == Domain.Jobs.JobStatus.Pending), cancellationToken);
            if (!active)
            {
                // A completion or reset may have committed between the two reads.
                refTest = await context.RefTests.AsNoTracking()
                    .FindByParticipantCredentialAsync(token, sessionTokenService, cancellationToken)
                    ?? throw new RefTestNotFoundException();
            }
            return refTest.ToParticipantDto((timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime,
                submissionFailed: !active && refTest.PendingSubmissionId == submissionId);
        }

        if (!refTest.IsExpired(configuration.ExpirationIfNotStarted, timeProvider?.GetUtcNow().UtcDateTime))
            return refTest.ToParticipantDto((timeProvider ?? TimeProvider.System).GetUtcNow().UtcDateTime);

        // Enqueue a specific job to handle this expired test
        var action = refTest.Status == RefTestStatus.InProgress
            ? RefTestExpirationAction.AutoComplete
            : RefTestExpirationAction.MarkAsExpired;

        await jobEnqueueService.EnqueueRefTestExpirationAsync(
            new RefTestExpirationPayload(refTest.Id, action, refTest.Version),
            cancellationToken: cancellationToken);

        throw new RefTestExpiredException();
    }

    /// <summary>
    /// Check the save-time comparison independently of suggestion filters and pagination.
    /// The bounded list and count come from the same materialized read.
    /// </summary>
    [Authorize(Policy = Permissions.RefTests.ViewTitles)]
    [UsePaging(IncludeTotalCount = true)]
    public static async Task<List<RefTestTitleDto>> ResolveTitleMatchAsync(
        string value, RefTestManagementContext context, CancellationToken cancellationToken)
    {
        var rows = await RefTestTitleResolution.MatchesAsync(context, value, cancellationToken);
        return rows.Select(row => new RefTestTitleDto { Id = row.Id, Value = row.Value }).ToList();
    }

    /// <summary>
    /// Get all RefTest titles
    /// </summary>
    /// <param name="context">The database context for accessing RefTest titles and related entities.</param>
    /// <returns>A list of RefTestTitleDto objects.</returns>
    [Authorize(Policy = Permissions.RefTests.ViewTitles)]
    [UsePaging]
    [UseProjection]
    [UseFiltering<RefTestTitleFilterType>]
    [UseSorting<RefTestTitleSortType>]
    public static IQueryable<RefTestTitleDto> GetRefTestTitles(RefTestManagementContext context, ISortingContext sorting)
    {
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
    public static IQueryable<RefTestDto> GetRefTests(RefTestManagementContext context, ISortingContext sorting)
    {
        OrderByIdAsDefaultOrTieBreaker(sorting, (RefTestDto x) => x.Id);
        return context.RefTests
            .AsNoTracking()
            .Include(x => x.Title)
            .Select(RefTestMappings.ToDto);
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
    /// <param name="cancellationToken">Token for cancellation of the operation.</param>
    /// <returns>A list of questions matching the specified number.</returns>
    [Authorize(Policy = Permissions.Questions.Search)]
    public static Task<List<Question>> SearchQuestionsByNumber(string? number,
        [Service] IIhfRulesQuestionsService ihfRulesQuestionsService, CancellationToken cancellationToken)
        => ihfRulesQuestionsService.SearchQuestionsByNumberAsync(number, cancellationToken);

    /// <summary>
    /// Get questions by number
    /// </summary>
    /// <param name="numbers">The list of question numbers to retrieve.</param>
    /// <param name="ihfRulesQuestionsService">The service for accessing IHF rules questions.</param>
    /// <param name="cancellationToken"></param>
    /// <returns></returns>
    [Authorize(Policy = Permissions.Questions.View)]
    public static Task<List<Question>> GetQuestionsByNumber(List<string> numbers,
        [Service] IIhfRulesQuestionsService ihfRulesQuestionsService, CancellationToken cancellationToken)
        => ihfRulesQuestionsService.GetQuestionsByNumberAsync(numbers, cancellationToken);

}
