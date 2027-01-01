using System.Collections.Immutable;
using System.Reflection;
using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.Models;
using Handball.Belgium.RefTestManagement.Application.RefTestTemplates;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Microsoft.EntityFrameworkCore;
using static Handball.Belgium.RefTestManagement.Application.Settings.SettingId;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class TemplateServiceTests
{
    [Fact]
    public async Task RequiredGrantsAndDestinationSwitchesAreCheckedBeforeStorage()
    {
        var ct = TestContext.Current.CancellationToken;
        // Any call into this proxy is an unexpected read or write.
        var fixture = new TemplateFixture(DispatchProxy.Create<IRefTestTemplateStore, ExamSessionFixture.ServiceProxy>());
        var service = fixture.Service;
        var granted = fixture.Grants;
        var id = Guid.NewGuid();
        foreach (var denied in new[] { granted with { View = false }, granted with { Create = false },
                     granted with { CreateSession = false }, granted with { Edit = false } })
        {
            fixture.Grants = denied;
            if (denied.Edit)
            {
                await Denied(service.ListAsync(true, null, 0, 20, fixture.Authorize, ct));
                await Denied(service.PreviewAsync(true, id, 1, fixture.Authorize, ct));
            }
            await Denied(service.CreateAsync(true, "Draft", TemplateFixture.Fixed, fixture.Marker(true), fixture.Authorize, ct));
            await Denied(service.UpdateAsync(true, id, 1, "Edit", TemplateFixture.Fixed, fixture.Marker(true), fixture.Authorize, ct));
            await Denied(service.RetireAsync(true, id, 1, fixture.Authorize, ct));
        }
        fixture.Grants = granted with { NeedsApproval = true };
        foreach (var feature in new[] { FeatureTemplates, FeatureCreateStandalone, FeatureCreateSessions, FeatureSubmitForApproval })
        {
            fixture.Disable(feature);
            var error = await Assert.ThrowsAsync<SettingsValidationException>(() =>
                service.PreviewAsync(feature != FeatureCreateStandalone, id, 1, fixture.Authorize, ct));
            Assert.Equal(FeatureAccess.Disabled, error.Code);
            fixture.Enable(feature);
        }
        fixture.Unavailable = true;
        Assert.Equal(FeatureAccess.Unavailable, (await Assert.ThrowsAsync<SettingsValidationException>(() =>
            service.ListAsync(false, null, 0, 20, fixture.Authorize, ct))).Code);
        Assert.Equal(0, fixture.Lookups);

        static async Task Denied(Task operation) =>
            Assert.Equal("TEMPLATE_FORBIDDEN", (await Assert.ThrowsAsync<TemplateException>(() => operation)).Code);
    }

    [Fact]
    public async Task InvalidInputMissingAndStaleSourcesFailBeforeLookup()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await TemplateDatabase.OpenAsync(ct);
        var fixture = new TemplateFixture(db.Store());
        var service = fixture.Service;
        var id = Guid.NewGuid();
        await Invalid(service.PreviewAsync(false, Guid.Empty, 1, fixture.Authorize, ct));
        await Invalid(service.PreviewAsync(false, id, 0, fixture.Authorize, ct));
        await Invalid(service.ListAsync(false, null, 0, 51, fixture.Authorize, ct));
        await Invalid(service.ListAsync(false, new string('a', 101), 0, 20, fixture.Authorize, ct));
        await Invalid(service.CreateAsync(false, " ", TemplateFixture.Fixed, fixture.Marker(), fixture.Authorize, ct));
        Assert.Equal("TEMPLATE_NOT_FOUND", (await Assert.ThrowsAsync<TemplateStoreException>(() =>
            service.PreviewAsync(false, id, 1, fixture.Authorize, ct))).Code);
        var saved = await fixture.CreateAsync(TemplateFixture.Shared, ct);
        Assert.Equal("TEMPLATE_CONFLICT", (await Assert.ThrowsAsync<TemplateStoreException>(() =>
            service.UpdateAsync(false, saved.Id, 2, "Edit", TemplateFixture.Fixed, fixture.Marker(), fixture.Authorize, ct))).Code);
        foreach (var marker in new[] { "", fixture.Marker(true) })
            Assert.Equal("CREATION_DEFAULTS_STALE", (await Assert.ThrowsAsync<SettingsValidationException>(() =>
                service.CreateAsync(false, "Draft", TemplateFixture.Fixed, marker, fixture.Authorize, ct))).Code);
        Assert.Equal(0, fixture.Lookups);
        Assert.Equal(1, await db.Db.AuditEvents.CountAsync(ct));

        static async Task Invalid(Task operation) =>
            Assert.Equal("TEMPLATE_INVALID", (await Assert.ThrowsAsync<TemplateException>(() => operation)).Code);
    }

    [Fact]
    public async Task SavingChecksChoicesBeforeLookupAndRechecksLiveAccessAndDefaultsAfterwards()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await TemplateDatabase.OpenAsync(ct);
        var fixture = new TemplateFixture(db.Store());
        foreach (var feature in new[] { FeatureChooseQuestions, FeatureLookupQuestions, FeatureCustomWindows,
                     FeatureNewAutoInvitations, FeatureNewAutoResults, FeatureCustomScoring, FeatureCustomPublication })
        {
            fixture.Disable(feature);
            Assert.Equal(FeatureAccess.Disabled, (await Assert.ThrowsAsync<TemplateException>(() =>
                fixture.CreateAsync(TemplateFixture.Fixed, ct))).Code);
            fixture.Enable(feature);
        }
        Assert.Equal(0, fixture.Lookups);
        fixture.DuringLookup = () => fixture.Grants = fixture.Grants with { Edit = false };
        Assert.Equal("TEMPLATE_FORBIDDEN", (await Assert.ThrowsAsync<TemplateException>(() =>
            fixture.CreateAsync(TemplateFixture.Fixed, ct))).Code);
        fixture.Grants = fixture.Grants with { Edit = true };
        fixture.DuringLookup = () => fixture.Disable(FeatureCustomScoring);
        Assert.Equal(FeatureAccess.Disabled, (await Assert.ThrowsAsync<TemplateException>(() =>
            fixture.CreateAsync(TemplateFixture.Fixed, ct))).Code);
        fixture.Enable(FeatureCustomScoring);
        fixture.DuringLookup = () => fixture.Values = fixture.Values with
        {
            Standalone = new(PublicationMode.Manual, PublicationMode.Manual)
        };
        Assert.Equal("CREATION_DEFAULTS_STALE", (await Assert.ThrowsAsync<SettingsValidationException>(() =>
            fixture.CreateAsync(TemplateFixture.Fixed, ct))).Code);
        fixture.DuringLookup = null;
        fixture.Matches = ["A"];
        var missing = await Assert.ThrowsAsync<TemplateException>(() => fixture.CreateAsync(TemplateFixture.Fixed, ct));
        Assert.Equal("REFTEST_QUESTIONS_MISSING", missing.Code);
        Assert.Equal(new TemplateProblem("questions", missing.Code, 1), Assert.Single(missing.Problems));
        Assert.Equal(4, fixture.Lookups);
        Assert.False(await db.Db.RefTestTemplates.AnyAsync(ct));
        Assert.False(await db.Db.AuditEvents.AnyAsync(ct));
    }

    [Fact]
    public async Task HiddenSourceFieldsBlockReplacementButNeverBlockRetirement()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await TemplateDatabase.OpenAsync(ct);
        var fixture = new TemplateFixture(db.Store());
        var saved = await fixture.CreateAsync(TemplateFixture.Fixed, ct);
        var granted = fixture.Grants;
        foreach (var denied in new[] { granted with { CanLookup = false }, granted with { CanScore = false },
                     granted with { CanPublish = false } })
        {
            fixture.Grants = denied;
            Assert.Equal("TEMPLATE_FORBIDDEN", (await Assert.ThrowsAsync<TemplateException>(() =>
                fixture.Service.UpdateAsync(false, saved.Id, saved.Version, "Rename", TemplateFixture.Shared,
                    fixture.Marker(), fixture.Authorize, ct))).Code);
        }
        fixture.Grants = granted;
        fixture.Disable(FeatureCustomWindows);
        Assert.Equal(FeatureAccess.Disabled, (await Assert.ThrowsAsync<TemplateException>(() =>
            fixture.Service.UpdateAsync(false, saved.Id, saved.Version, "Rename", TemplateFixture.Fixed,
                fixture.Marker(), fixture.Authorize, ct))).Code);
        fixture.Grants = granted with { CanLookup = false, CanScore = false, CanPublish = false };
        var retired = await fixture.Service.RetireAsync(false, saved.Id, saved.Version, fixture.Authorize, ct);
        Assert.Equal(2, retired.Version);
        Assert.Empty((await fixture.Service.ListAsync(false, null, 0, 20, fixture.Authorize, ct)).Items);
        Assert.Equal(1, fixture.Lookups);
        Assert.Equal(2, await db.Db.AuditEvents.CountAsync(ct));
    }

    [Fact]
    public async Task TimedTemplatesNeedNoDatesBatchSearchOrDispatchAndChangesAreExplicit()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await TemplateDatabase.OpenAsync(ct);
        var fixture = new TemplateFixture(db.Store());
        foreach (var feature in new[] { FeatureCreateBatch, FeatureSearchQuestions, FeaturePasteQuestions,
                     FeatureDispatchInvitations, FeatureDispatchResults })
            fixture.Disable(feature);
        var saved = await fixture.CreateAsync(TemplateFixture.Fixed, ct);
        var listed = await fixture.Service.ListAsync(false, "library", 0, 20, fixture.Authorize, ct);
        Assert.Equal(saved, Assert.Single(listed.Items));
        Assert.Equal(1, fixture.Lookups);
        var updated = await fixture.Service.UpdateAsync(false, saved.Id, 1, "Changed", TemplateFixture.Shared,
            fixture.Marker(), fixture.Authorize, ct);
        Assert.Equal(2, updated.Version);
        Assert.Equal(updated, await fixture.Service.UpdateAsync(false, saved.Id, 2, "Changed", TemplateFixture.Shared,
            fixture.Marker(), fixture.Authorize, ct));
        Assert.Equal(1, fixture.Lookups);
        Assert.Equal(2, await db.Db.AuditEvents.CountAsync(ct));
        Assert.False(await db.Db.Jobs.AnyAsync(ct));
        Assert.False(await db.Db.RefTests.AnyAsync(ct));
    }
}

internal sealed class TemplateFixture : ISettingsStore
{
    internal static readonly ReusableExamConfiguration Shared = new(
        new(ExamQuestionSelection.SharedRandom, 20), 45, InvitationMode.Disabled, false);
    internal static readonly ReusableExamConfiguration Fixed = new(
        new(ExamQuestionSelection.Fixed, 2, ["A", "B"]), 45, InvitationMode.Scheduled, true,
        new(80, 1, -1, 0, false, false), new(PublicationMode.Immediate, PublicationMode.Manual));
    internal TemplateAccess Grants { get; set; } = new(true, true, true, true, false, true, true, true);
    internal SettingsValues Values { get; set; } = SettingsBaseline.Default.Values;
    internal TemplateService Service { get; }
    internal bool Unavailable { get; set; }
    internal int Lookups { get; private set; }
    internal Action? DuringLookup { get; set; }
    internal Func<Task>? ConcurrentEdit { get; set; }
    internal string[] Matches { get; set; } = ["B", "A"];

    internal TemplateFixture(IRefTestTemplateStore store)
    {
        Enable(FeatureTemplates);
        var questions = DispatchProxy.Create<IIhfRulesQuestionsService, ExamSessionFixture.ServiceProxy>();
        ((ExamSessionFixture.ServiceProxy)(object)questions).Call = (method, _) =>
            method == nameof(IIhfRulesQuestionsService.GetQuestionsByNumberAsync)
                ? LookupAsync()
                : throw new InvalidOperationException();
        Service = new TemplateService(store, FeatureCreationTests.Access(this), questions, TimeProvider.System);
    }

    private async Task<List<Question>> LookupAsync()
    {
        Lookups++;
        DuringLookup?.Invoke();
        if (ConcurrentEdit is not null) await ConcurrentEdit();
        return Matches.Select(n => new Question($"id-{n}", new Dictionary<string, string>(), []) { Number = n }).ToList();
    }

    internal void Disable(SettingId id) => Values = Values with { Features = Values.Features.With(id, false) };
    internal void Enable(SettingId id) => Values = Values with { Features = Values.Features.With(id, true) };
    internal Task<TemplateAccess> Authorize(CancellationToken ct) => Task.FromResult(Grants);
    internal string Marker(bool inSession = false) => ExamCreationDefaults.From(Values, inSession).Marker;
    internal Task<TemplateSummary> CreateAsync(ReusableExamConfiguration config, CancellationToken ct) =>
        Service.CreateAsync(false, "Library", config, Marker(), Authorize, ct);

    public Task<SettingsSnapshot> ReadAsync(CancellationToken ct) =>
        Unavailable ? throw new InvalidOperationException() : Task.FromResult(SettingsResolver.Resolve(
            SettingsBaseline.Default with { Values = Values }, 0, ImmutableDictionary<SettingId, SettingValue>.Empty));

    public Task<SettingsSnapshot> CommitAsync(long revision, IReadOnlyList<SettingsChange> edits, CancellationToken ct) =>
        throw new NotSupportedException();
}
