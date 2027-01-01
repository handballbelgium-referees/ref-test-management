using Handball.Belgium.RefTestManagement.Application.Settings;
using static Handball.Belgium.RefTestManagement.Application.Settings.SettingId;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class FeaturePolicyTests
{
    [Fact]
    public void TemplatesRequireAtLeastOneCreationDestinationAndNeverChangeExistingExamsOrQueues()
    {
        var on = FeatureSelection.Defaults.With(FeatureTemplates, true);
        Assert.True(on.Available(FeatureTemplates));
        Assert.True(on.With(FeatureCreateSessions, false).Available(FeatureTemplates));
        Assert.True(on.With(FeatureCreateStandalone, false).Available(FeatureTemplates));
        var inactive = on.With(FeatureCreateStandalone, false).With(FeatureCreateSessions, false);
        Assert.True(inactive.Available(FeatureAddSessionEntries));
        var impact = FeatureImpact.Describe(FeatureCatalog.Get(FeatureTemplates), inactive);
        Assert.True(impact.Configured);
        Assert.False(impact.Available);
        Assert.Equal([FeatureCreateStandalone, FeatureCreateSessions], impact.BlockedBy);
        Assert.Equal(ExistingExamEffect.KeepPolicies, impact.Existing);
        Assert.Equal(QueueEffect.Unchanged, impact.Queue);
        Assert.Null(impact.QueueId);
    }

    [Fact]
    public void GroupManagementIsIndependentAndImportNeedsANewCreationDestination()
    {
        var both = FeatureSelection.Defaults.With(FeatureManageParticipantGroups, true)
            .With(FeatureImportParticipantGroups, true).With(FeaturePasteParticipants, false);
        Assert.True(both.With(FeatureManageParticipantGroups, false).Available(FeatureImportParticipantGroups));
        Assert.True(both.With(FeatureImportParticipantGroups, false).Available(FeatureManageParticipantGroups));
        Assert.True(both.With(FeatureCreateStandalone, false).Available(FeatureImportParticipantGroups));
        Assert.True(both.With(FeatureCreateSessions, false).Available(FeatureImportParticipantGroups));
        var none = both.With(FeatureCreateStandalone, false).With(FeatureCreateSessions, false);
        Assert.True(none.Available(FeatureAddSessionEntries));
        var manage = FeatureImpact.Describe(FeatureCatalog.Get(FeatureManageParticipantGroups), none);
        var import = FeatureImpact.Describe(FeatureCatalog.Get(FeatureImportParticipantGroups), none);
        Assert.True(manage.Available);
        Assert.Empty(manage.BlockedBy);
        Assert.True(import.Configured);
        Assert.False(import.Available);
        Assert.Equal([FeatureCreateStandalone, FeatureCreateSessions], import.BlockedBy);
        foreach (var impact in new[] { manage, import })
        {
            Assert.Equal(ExistingExamEffect.KeepCommitments, impact.Existing);
            Assert.Equal(QueueEffect.Unchanged, impact.Queue);
            Assert.Null(impact.QueueId);
        }
    }

    [Fact]
    public void DisablingParentsDoesNotEraseSavedChildChoices()
    {
        var initial = FeatureSelection.Defaults;
        var next = initial.With(FeatureCreateStandalone, false).With(FeatureLookupQuestions, false)
            .With(FeatureChangeConfiguration, false).With(FeatureDispatchReports, false);
        foreach (var id in new[] { FeatureCreateBatch, FeaturePasteQuestions, FeatureRedrawQuestions, FeatureRequestReports })
        {
            Assert.True(next[id]);
            Assert.False(next.Available(id));
        }
        Assert.True(next.Available(FeaturePasteParticipants));
        Assert.True(next.Available(FeatureCreateSessions));
        Assert.True(next.With(FeatureLookupQuestions, true).Available(FeaturePasteQuestions));
        Assert.False(next.With(FeatureCreateSessions, false).With(FeatureAddSessionEntries, false)
            .Available(FeaturePasteParticipants));
        Assert.Equal(initial, initial.With(FeatureCreateSessions, false).With(FeatureCreateSessions, true));
    }

    [Fact]
    public void ReviewedChangesValidateTheWholeBatchAndRetainTheOriginalOnFailure()
    {
        var initial = SettingsResolver.Resolve(SettingsBaseline.Default, 0,
            System.Collections.Immutable.ImmutableDictionary<SettingId, SettingValue>.Empty);
        SettingsChange[] noFormats = [new(FeatureReportExcel, new(Flag: false)), new(FeatureReportPdf, new(Flag: false))];
        var error = Assert.Throws<SettingsValidationException>(() => SettingsResolver.Apply(initial, noFormats));
        Assert.Equal("REPORT_FORMAT_REQUIRED", error.Code);
        Assert.Empty(initial.Overrides);
        foreach (var format in noFormats)
            Assert.True(SettingsResolver.Apply(initial, [format]).Values.Features.Available(FeatureRequestReports));

        SettingsChange[] edits = [..noFormats, new(FeatureRequestReports, new(Flag: false)), new(BatchSize, new(12))];
        var changed = SettingsResolver.Apply(initial, edits);
        Assert.Equal(changed.Values.Features, SettingsResolver.Apply(initial, edits.Reverse()).Values.Features);
        Assert.Equal(12, changed.Values.BatchSize);
        Assert.Throws<SettingsValidationException>(() => SettingsResolver.Apply(changed, [new(FeatureRequestReports, null)]));
        var allOff = SettingsResolver.Apply(initial,
            FeatureCatalog.All.Select(f => new SettingsChange(f.Id, new(Flag: false))));
        Assert.All(FeatureCatalog.All, f => Assert.False(allOff.Values.Features.Available(f.Id)));
        // Pinning false is auditable even for switches that already inherit false.
        Assert.Equal(48, SettingsCommit.Differences(initial, allOff).Count);
    }
}
