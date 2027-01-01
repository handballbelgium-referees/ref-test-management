using Handball.Belgium.RefTestManagement.Application.Abstractions;
using Handball.Belgium.RefTestManagement.Application.RefTests;
using Handball.Belgium.RefTestManagement.Application.RefTestTemplates;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.ExamSessions;
using Handball.Belgium.RefTestManagement.Domain.RefTests;
using Microsoft.EntityFrameworkCore;
using static Handball.Belgium.RefTestManagement.Application.Settings.SettingId;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class TemplatePreviewTests
{
    [Fact]
    public async Task RestrictedFieldsExposeOnlyTheirProblemsWithoutSubstitutingDefaults()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await TemplateDatabase.OpenAsync(ct);
        var fixture = new TemplateFixture(db.Store());
        var saved = await fixture.CreateAsync(TemplateFixture.Fixed, ct);
        fixture.Grants = fixture.Grants with { CanLookup = false, CanScore = false, CanPublish = false, Edit = false };
        fixture.Disable(FeatureCustomWindows);
        fixture.Disable(FeatureNewAutoResults);
        var preview = await fixture.Service.PreviewAsync(false, saved.Id, 1, fixture.Authorize, ct);
        Assert.Null(preview.Selection);
        Assert.Null(preview.SpecificQuestionNumbers);
        Assert.Null(preview.ScoringOverride);
        Assert.Null(preview.PublicationOverride);
        Assert.False(preview.InheritScoring);
        Assert.False(preview.InheritPublication);
        Assert.Null(preview.InvitationMode);
        Assert.Null(preview.SendAutomatedResults);
        Assert.Equal(5, preview.Problems.Count);
        foreach (var field in new[] { "questions", "scoring", "publication" })
            Assert.Contains(new TemplateProblem(field, "TEMPLATE_FORBIDDEN"), preview.Problems);
        foreach (var field in new[] { "invitations", "results" })
            Assert.Contains(new TemplateProblem(field, FeatureAccess.Disabled), preview.Problems);
        Assert.Equal(1, fixture.Lookups);
        Assert.Equal(1, await db.Db.AuditEvents.CountAsync(ct));
    }

    [Fact]
    public async Task RevocationDuringLookupPreventsDisclosureOfPositionsAndOtherProtectedChoices()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await TemplateDatabase.OpenAsync(ct);
        var fixture = new TemplateFixture(db.Store());
        var saved = await fixture.CreateAsync(TemplateFixture.Fixed, ct);
        fixture.Matches = [];
        fixture.DuringLookup = () =>
        {
            fixture.Grants = fixture.Grants with { CanLookup = false, CanScore = false };
            fixture.Disable(FeatureCustomPublication);
        };
        var preview = await fixture.Service.PreviewAsync(false, saved.Id, 1, fixture.Authorize, ct);
        Assert.Null(preview.SpecificQuestionNumbers);
        Assert.Null(preview.ScoringOverride);
        Assert.Null(preview.PublicationOverride);
        Assert.Equal(3, preview.Problems.Count);
        Assert.All(preview.Problems, problem => Assert.Null(problem.Position));
        fixture.Grants = fixture.Grants with { CanLookup = true };
        fixture.DuringLookup = () => fixture.Grants = fixture.Grants with { View = false };
        Assert.Equal("TEMPLATE_FORBIDDEN", (await Assert.ThrowsAsync<TemplateException>(() =>
            fixture.Service.PreviewAsync(false, saved.Id, 1, fixture.Authorize, ct))).Code);
        Assert.Equal(3, fixture.Lookups);
    }

    [Theory]
    [InlineData(true, "TEMPLATE_NOT_FOUND")]
    [InlineData(false, "TEMPLATE_CONFLICT")]
    public async Task AConcurrentChangeInvalidatesTheEntirePreview(bool retire, string code)
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await TemplateDatabase.OpenAsync(ct);
        var fixture = new TemplateFixture(db.Store());
        var saved = await fixture.CreateAsync(TemplateFixture.Fixed, ct);
        fixture.ConcurrentEdit = () => retire
            ? db.Store().RetireAsync(saved.Id, 1, DateTime.UtcNow, ct)
            : db.Store().UpdateAsync(saved.Id, 1, "Edit", TemplateFixture.Shared, DateTime.UtcNow, ct);
        var rejection = await Assert.ThrowsAsync<TemplateStoreException>(() =>
            fixture.Service.PreviewAsync(false, saved.Id, 1, fixture.Authorize, ct));
        Assert.Equal(code, rejection.Code);
        Assert.Equal(2, fixture.Lookups);
        Assert.Equal(2, await db.Db.AuditEvents.CountAsync(ct));
    }

    [Fact]
    public async Task MissingPositionsKeepTheOriginalSelectionAndOutagesAreNeverMissingNumbers()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await TemplateDatabase.OpenAsync(ct);
        var fixture = new TemplateFixture(db.Store());
        var saved = await fixture.CreateAsync(TemplateFixture.Fixed, ct);
        fixture.Matches = ["B"];
        var preview = await fixture.Service.PreviewAsync(false, saved.Id, 1, fixture.Authorize, ct);
        Assert.Equal(ExamQuestionSelection.Fixed, preview.Selection);
        Assert.Equal(2, preview.NumberOfQuestions);
        Assert.Equal(["A", "B"], preview.SpecificQuestionNumbers);
        Assert.Equal(new TemplateProblem("questions", "REFTEST_QUESTIONS_MISSING", 0), Assert.Single(preview.Problems));
        Assert.Equal(TemplateFixture.Fixed.ScoringOverride, preview.ScoringOverride);
        Assert.Equal(TemplateFixture.Fixed.PublicationOverride, preview.PublicationOverride);
        Assert.Equal(InvitationMode.Scheduled, preview.InvitationMode);
        Assert.True(preview.SendAutomatedResults);
        fixture.DuringLookup = () => throw new TimeoutException();
        Assert.Equal("REFTEST_QUESTIONS_UNAVAILABLE", (await Assert.ThrowsAsync<FixedQuestionSelectionException>(() =>
            fixture.Service.PreviewAsync(false, saved.Id, 1, fixture.Authorize, ct))).Code);
        Assert.Equal(1, await db.Db.AuditEvents.CountAsync(ct));
    }

    [Fact]
    public async Task InheritedRulesUseFreshDestinationDefaultsWithoutADrawOrCustomGrants()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await TemplateDatabase.OpenAsync(ct);
        var fixture = new TemplateFixture(db.Store());
        fixture.Grants = fixture.Grants with { CanLookup = false, CanScore = false, CanPublish = false };
        var saved = await fixture.CreateAsync(TemplateFixture.Shared, ct);
        fixture.Values = fixture.Values with { Session = new(PublicationMode.Manual, PublicationMode.Manual) };
        var preview = await fixture.Service.PreviewAsync(true, saved.Id, 1, fixture.Authorize, ct);
        Assert.Equal(fixture.Marker(true), preview.Defaults.Marker);
        Assert.Equal(fixture.Values.Session, preview.Defaults.Publication);
        Assert.True(preview.InheritPublication);
        Assert.True(preview.InheritScoring);
        Assert.Equal(ExamQuestionSelection.SharedRandom, preview.Selection);
        Assert.Null(preview.SpecificQuestionNumbers);
        Assert.Empty(preview.Problems);
        Assert.Equal(0, fixture.Lookups);
    }

    [Fact]
    public async Task IncompatibleVisiblePolicyCanBeCorrectedButCannotBeSavedUnchanged()
    {
        var ct = TestContext.Current.CancellationToken;
        await using var db = await TemplateDatabase.OpenAsync(ct);
        var fixture = new TemplateFixture(db.Store());
        var config = new ReusableExamConfiguration(new(ExamQuestionSelection.RandomPerParticipant, 3), 15,
            InvitationMode.AtOpening, false, publicationOverride: new(PublicationMode.Immediate, PublicationMode.SessionClose));
        var saved = await fixture.Service.CreateAsync(true, "Session", config, fixture.Marker(true), fixture.Authorize, ct);
        fixture.Disable(FeatureIndividualDraw);
        var preview = await fixture.Service.PreviewAsync(false, saved.Id, 1, fixture.Authorize, ct);
        Assert.Equal(config.PublicationOverride, preview.PublicationOverride);
        Assert.Null(preview.Selection);
        Assert.Contains(new TemplateProblem("questions", FeatureAccess.Disabled), preview.Problems);
        Assert.Contains(new TemplateProblem("publication", "REFTEST_PUBLICATION_INVALID"), preview.Problems);
        fixture.Enable(FeatureIndividualDraw);
        Assert.Equal("REFTEST_PUBLICATION_INVALID", (await Assert.ThrowsAsync<TemplateException>(() =>
            fixture.CreateAsync(config, ct))).Code);
        var edited = await fixture.Service.UpdateAsync(false, saved.Id, 1, "Shared", TemplateFixture.Shared,
            fixture.Marker(), fixture.Authorize, ct);
        Assert.Equal(2, edited.Version);
        Assert.Equal(0, fixture.Lookups);
    }
}
