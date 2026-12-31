using Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Shared;
using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Infrastructure.Queries;
using SessionReads = Handball.Belgium.RefTestManagement.Infrastructure.Queries.ExamSessionQueries;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Queries;

public static class DataLoaders
{
    /// <summary>
    /// Share a decision among nested fields and aliases in this request, without a settings
    /// query per result row. Commands, subscriptions and participant reads have separate paths.
    /// </summary>
    [DataLoader]
    public static async Task<IReadOnlyDictionary<SettingId, StaffFeatureDecision>> GetStaffFeatureById(
        IReadOnlyList<SettingId> ids, IServiceProvider services, CancellationToken cancellationToken)
    {
        var access = services.GetService<FeatureAccess>();
        var snapshot = access is null ? null : await access.TryReadAsync(cancellationToken);
        return ids.Distinct().ToDictionary(id => id, id => new StaffFeatureDecision(
            snapshot is null ? FeatureAccess.Unavailable :
            snapshot.Values.Features.Available(id) ? null : FeatureAccess.Disabled));
    }

    [DataLoader]
    public static async Task<IReadOnlyDictionary<Guid, AttemptPublicationRead>> GetStaffPublicationById(
        IReadOnlyList<Guid> ids, IDbContextFactory<RefTestManagementContext> factory, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        return await SessionReads.Publication(db, ids, bySession: false)
            .ToDictionaryAsync(row => row.Id, cancellationToken);
    }

    [DataLoader]
    public static async Task<IReadOnlyDictionary<Guid, StaffSessionPublicationRead>> GetStaffSessionPublicationById(
        IReadOnlyList<Guid> ids, IDbContextFactory<RefTestManagementContext> factory, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var attempts = await SessionReads.Publication(db, ids, bySession: true).ToListAsync(cancellationToken);
        var bySession = attempts.ToLookup(row => row.SessionId);
        // Re-read the guard after the roster. Compare it with the original detail header in the
        // resolver so a concurrent release or exclusion cannot leave the counts out of date.
        return await db.ExamSessions.AsNoTracking().Where(session => ids.Contains(session.Id))
            .ToDictionaryAsync(session => session.Id, session =>
                new StaffSessionPublicationRead(session, [.. bySession[session.Id]]), cancellationToken);
    }

    /// <summary>Batch only authorized scoring selections. Keep the completion key entirely server-side.</summary>
    [DataLoader]
    public static async Task<IReadOnlyDictionary<Guid, StaffScoringRead>> GetStaffScoringById(
        IReadOnlyList<Guid> ids, IDbContextFactory<RefTestManagementContext> factory, CancellationToken cancellationToken)
    {
        await using var db = await factory.CreateDbContextAsync(cancellationToken);
        var rows = db.RefTests.AsNoTracking().Where(t => ids.Contains(t.Id) && !t.IsAnonymized)
            .Select(t => new { t.Id, t.Version, t.Status, t.ScoringPolicy, t.Passed, t.CompletionId,
                t.Percentage, t.AnswerScore, t.AnswerTotal });
        return await rows.ToDictionaryAsync(t => t.Id, t => new StaffScoringRead(t.Version,
            StaffScoringPolicyDto.From(t.ScoringPolicy), ScoringResults.Verify(t.Status == RefTestStatus.Completed,
                t.Percentage, t.ScoringPolicy, t.Passed, t.CompletionId, t.AnswerScore, t.AnswerTotal)), cancellationToken);
    }

    [DataLoader]
    public static async Task<IReadOnlyDictionary<Guid, RefTestDto>> GetRefTestById(
        IReadOnlyList<Guid> ids,
        IDbContextFactory<RefTestManagementContext> contextFactory,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.RefTests
            .AsNoTracking()
            .Include(x => x.Title)
            .Where(x => ids.Contains(x.Id))
            .Select(RefTestMappings.ToDto)
            .ToDictionaryAsync(x => x.Id, cancellationToken);
    }

    [DataLoader]
    public static async Task<IReadOnlyDictionary<Guid, RefTestTitleDto>> GetRefTestTitleById(
        IReadOnlyList<Guid> ids,
        IDbContextFactory<RefTestManagementContext> contextFactory,
        CancellationToken cancellationToken)
    {
        await using var context = await contextFactory.CreateDbContextAsync(cancellationToken);
        return await context.RefTestTitles
            .AsNoTracking()
            .Where(x => ids.Contains(x.Id))
            .Select(RefTestTitleMappings.ToDto)
            .ToDictionaryAsync(x => x.Id, cancellationToken);
    }

    /// <summary>
    /// Batches question lookups across every RefTest resolved in one request: one IHF call per
    /// distinct combination of options instead of one per RefTest. Within a request, RefTests that
    /// share a question also share its (possibly shuffled) answer order.
    /// </summary>
    [DataLoader]
    public static async Task<IReadOnlyDictionary<QuestionKey, Question>> GetQuestionByKey(
        IReadOnlyList<QuestionKey> keys,
        IServiceProvider services,
        CancellationToken cancellationToken)
    {
        // Only the staff RefTest field uses this loader. Checking once after collecting its keys
        // keeps aliases and sibling rows in the same batch. Participants use a separate resolver.
        await MutationErrorHandling.RequireFeaturesAsync(services.GetService<FeatureAccess>(), 1,
            cancellationToken, SettingId.FeatureStaffQuestionReview);
        var questionsService = services.GetRequiredService<IIhfRulesQuestionsService>();
        var result = new Dictionary<QuestionKey, Question>();
        foreach (var options in keys.GroupBy(key => key with { Id = string.Empty }))
        {
            var questions = await questionsService.GetQuestionsByIdAsync(
                [.. options.Select(key => key.Id).Distinct()],
                options.Key.IncludeNumber,
                options.Key.IncludeIsCorrect,
                options.Key.RandomAnswerOrder,
                cancellationToken);

            foreach (var question in questions)
                result[options.Key with { Id = question.Id }] = question;
        }

        return result;
    }
}

/// <summary>A question ID together with the options it is loaded with.</summary>
public sealed record QuestionKey(string Id, bool IncludeNumber, bool IncludeIsCorrect, bool RandomAnswerOrder);

public sealed record StaffSessionPublicationRead(ExamSession Session, AttemptPublicationRead[] Attempts);

public sealed record StaffFeatureDecision(string? ErrorCode);
