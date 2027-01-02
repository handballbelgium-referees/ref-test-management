using Handball.Belgium.RefTestManagement.Application.Settings;
using static Handball.Belgium.RefTestManagement.Application.Settings.SettingId;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class FeatureCatalogTests
{
    [Fact]
    public void EveryRegisteredSwitchHasAStableEditableBooleanAndExplicitOwner()
    {
        Assert.Equal(4, FeatureCatalog.Version);
        Assert.Equal(48, FeatureCatalog.All.Length);
        Assert.Equal(45, FeatureCatalog.All.Count(feature => feature.DefaultEnabled));
        Assert.Equal(FeatureTemplates, FeatureCatalog.All[45].Id);
        Assert.Equal(FeatureManageParticipantGroups, FeatureCatalog.All[46].Id);
        Assert.Equal(FeatureImportParticipantGroups, FeatureCatalog.All[47].Id);
        Assert.Equal(Enum.GetValues<SettingId>().Skip(14), FeatureCatalog.All.Select(f => f.Id));
        Assert.Equal(143, SettingCatalog.All.Length);
        Assert.Equal(62, SettingCatalog.All.Count(d => d.Id.HasValue));
        Assert.All(FeatureCatalog.All, feature =>
        {
            var setting = SettingCatalog.Get(feature.Id);
            Assert.Equal($"Features:{feature.Action}", setting.Key);
            Assert.Equal(SettingKind.Boolean, setting.Kind);
            Assert.Equal(SettingAccess.Live, setting.Access);
            Assert.Equal(SettingConsumer.Both, setting.Consumer);
            Assert.Equal(feature.Id is not (FeatureTemplates or FeatureManageParticipantGroups or
                FeatureImportParticipantGroups), feature.DefaultEnabled);
            Assert.Equal(feature.DefaultEnabled, FeatureSelection.Defaults.Available(feature.Id));
            Assert.False(string.IsNullOrWhiteSpace(feature.Owner));
            Assert.False(string.IsNullOrWhiteSpace(feature.Test));
        });
        Assert.Throws<SettingsValidationException>(() => FeatureSelection.Defaults[PassingPercentage]);
    }

    [Theory]
    [InlineData(FeatureManageParticipantGroups, FeatureImpactKind.StaffAction)]
    [InlineData(FeatureImportParticipantGroups, FeatureImpactKind.Creation)]
    public void ParticipantGroupSwitchesUseTheCreationRegistry(SettingId id, FeatureImpactKind impact)
    {
        var feature = FeatureCatalog.Get(id);
        Assert.Equal("Creation", feature.Group);
        Assert.Equal("Exam operations", feature.Owner);
        Assert.Equal(impact, feature.Impact);
        Assert.Equal("ParticipantGroupAuthorizationTests", feature.Test);
        Assert.Equal("DrainBeforeRemoval", feature.Retirement);
        Assert.Empty(feature.Requires);
    }

    [Fact]
    public void InvalidRegistrationsCannotBeConsumed()
    {
        var single = FeatureCatalog.Get(FeatureCreateStandalone);
        var batch = FeatureCatalog.Get(FeatureCreateBatch);
        Assert.Throws<SettingsValidationException>(() => FeatureCatalog.Check([single, single]));
        Assert.Throws<SettingsValidationException>(() => FeatureCatalog.Check([batch]));
        Assert.Throws<SettingsValidationException>(() => FeatureCatalog.Check([single with { Requires = [batch.Id] }, batch]));
        Assert.Throws<SettingsValidationException>(() => FeatureCatalog.Check([single with { Owner = "" }]));
        Assert.Throws<SettingsValidationException>(() => FeatureCatalog.Check([single with { Test = "" }]));
    }
}
