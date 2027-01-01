using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Handball.Belgium.RefTestManagement.Domain.RefTestTemplates;

namespace Handball.Belgium.RefTestManagement.Application.RefTestTemplates;

/// <summary>Staff library operations. No operation creates a sitting, draws questions or schedules mail.</summary>
public sealed class TemplateService(IRefTestTemplateStore store, FeatureAccess features,
    IIhfRulesQuestionsService questions, TimeProvider time)
{
    public async Task<TemplatePage> ListAsync(bool inSession, string? search, int offset, int limit,
        Func<CancellationToken, Task<TemplateAccess>> authorize, CancellationToken ct)
    {
        await ReviewAsync(inSession, false, authorize, ct);
        TemplatePage page;
        try
        {
            page = await store.ListAsync(search, offset, limit, ct);
        }
        catch (ArgumentException)
        {
            throw new TemplateException("TEMPLATE_INVALID");
        }
        await ReviewAsync(inSession, false, authorize, ct);
        return page;
    }

    public async Task<TemplatePreview> PreviewAsync(bool inSession, Guid id, long expectedVersion,
        Func<CancellationToken, Task<TemplateAccess>> authorize, CancellationToken ct)
    {
        await ReviewAsync(inSession, false, authorize, ct);
        var template = await ReadVersionAsync(id, expectedVersion, ct);
        var config = ReadConfiguration(template);
        var review = await ReviewAsync(inSession, false, authorize, ct);
        var problems = review.Problems(config);
        IReadOnlyList<int> missing = [];
        if (config.Questions.Mode == ExamQuestionSelection.Fixed && !problems.Any(p => p.Field == "questions"))
        {
            missing = await FixedQuestionSelection.MissingPositionsAsync(questions, config.Questions, ct);
            review = await ReviewAsync(inSession, false, authorize, ct);
            // An editor may have retired or replaced this selection while IHF was responding.
            await ReadVersionAsync(id, expectedVersion, ct);
            problems = review.Problems(config);
        }
        return TemplatePreview.From(Summary(template), config, review.Defaults, problems, missing);
    }

    public Task<TemplateSummary> CreateAsync(bool inSession, string name, ReusableExamConfiguration configuration,
        string expectedCreationMarker, Func<CancellationToken, Task<TemplateAccess>> authorize, CancellationToken ct) =>
        SaveAsync(inSession, null, new(name, configuration, expectedCreationMarker), authorize, ct);

    public Task<TemplateSummary> UpdateAsync(bool inSession, Guid id, long expectedVersion, string name,
        ReusableExamConfiguration configuration, string expectedCreationMarker,
        Func<CancellationToken, Task<TemplateAccess>> authorize, CancellationToken ct) =>
        SaveAsync(inSession, (id, expectedVersion), new(name, configuration, expectedCreationMarker), authorize, ct);

    public async Task<TemplateSummary> RetireAsync(bool inSession, Guid id, long expectedVersion,
        Func<CancellationToken, Task<TemplateAccess>> authorize, CancellationToken ct)
    {
        await ReviewAsync(inSession, true, authorize, ct);
        RequireVersion(id, expectedVersion);
        // Even a broken document or removed question must be retireable.
        return Summary(await store.RetireAsync(id, expectedVersion, time.GetUtcNow().UtcDateTime, ct));
    }

    private async Task<TemplateSummary> SaveAsync(bool inSession, (Guid Id, long Version)? target,
        TemplateSave command, Func<CancellationToken, Task<TemplateAccess>> authorize, CancellationToken ct)
    {
        var review = await ReviewAsync(inSession, true, authorize, ct);
        var name = command.NormalizeName();
        ReusableExamConfiguration? source = null;
        if (target is { } current)
        {
            source = ReadConfiguration(await ReadVersionAsync(current.Id, current.Version, ct));
            review = await ReviewAsync(inSession, true, authorize, ct);
        }

        command.Validate(review, source);
        var config = command.Configuration;
        if (config.Questions.Mode == ExamQuestionSelection.Fixed)
        {
            var missing = await FixedQuestionSelection.MissingPositionsAsync(questions, config.Questions, ct);
            review = await ReviewAsync(inSession, true, authorize, ct);
            command.Validate(review, source);
            TemplateSave.RequireValid([.. missing.Select(TemplateProblem.Missing)]);
        }

        // The store checks the whole reviewed revision and audits the actual change atomically.
        var now = time.GetUtcNow().UtcDateTime;
        var saved = target is { } edit
            ? await store.UpdateAsync(edit.Id, edit.Version, name, config, now, ct)
            : await store.CreateAsync(RefTestTemplate.Create(name, config, now), ct);
        return Summary(saved);
    }

    private async Task<TemplateReview> ReviewAsync(bool inSession, bool write,
        Func<CancellationToken, Task<TemplateAccess>> authorize, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var access = await authorize(ct);
        access.Require(inSession, write);
        return TemplateReview.From(access, (await features.ReadAsync(ct)).Values, inSession);
    }

    private async Task<RefTestTemplate> ReadVersionAsync(Guid id, long expectedVersion, CancellationToken ct)
    {
        RequireVersion(id, expectedVersion);
        var template = await store.ReadAsync(id, ct) ?? throw new TemplateStoreException("TEMPLATE_NOT_FOUND");
        if (template.Version != expectedVersion) throw new TemplateStoreException("TEMPLATE_CONFLICT");
        return template;
    }

    private static void RequireVersion(Guid id, long expectedVersion)
    {
        if (id == Guid.Empty || expectedVersion < 1) throw new TemplateException("TEMPLATE_INVALID");
    }

    private static ReusableExamConfiguration ReadConfiguration(RefTestTemplate template)
    {
        try
        {
            return template.ForDraft();
        }
        catch (JsonException)
        {
            throw new TemplateException("TEMPLATE_UNREADABLE");
        }
    }

    private static TemplateSummary Summary(RefTestTemplate template) =>
        new(template.Id, template.Name, template.Version, template.UpdatedAtUtc);
}
