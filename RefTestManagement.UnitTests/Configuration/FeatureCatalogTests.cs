using Handball.Belgium.RefTestManagement.Application.Settings;
using static Handball.Belgium.RefTestManagement.Application.Settings.SettingId;

namespace Handball.Belgium.RefTestManagement.UnitTests;

public sealed class FeatureCatalogTests
{
    [Fact]
    public void EveryRegisteredSwitchHasAStableEditableBooleanAndExplicitOwner()
    {
        Assert.Equal(3, FeatureCatalog.Version);
        Assert.Equal(46, FeatureCatalog.All.Length);
        Assert.Equal(FeatureTemplates, FeatureCatalog.All[^1].Id);
        Assert.Equal(Enum.GetValues<SettingId>().Skip(14), FeatureCatalog.All.Select(f => f.Id));
        Assert.Equal(139, SettingCatalog.All.Length);
        Assert.Equal(60, SettingCatalog.All.Count(d => d.Id.HasValue));
        Assert.All(FeatureCatalog.All, feature =>
        {
            var setting = SettingCatalog.Get(feature.Id);
            Assert.Equal($"Features:{feature.Action}", setting.Key);
            Assert.Equal(SettingKind.Boolean, setting.Kind);
            Assert.Equal(SettingAccess.Live, setting.Access);
            Assert.Equal(SettingConsumer.Both, setting.Consumer);
            Assert.Equal(feature.Id != FeatureTemplates, feature.DefaultEnabled);
            Assert.Equal(feature.DefaultEnabled, FeatureSelection.Defaults.Available(feature.Id));
            Assert.False(string.IsNullOrWhiteSpace(feature.Owner));
            Assert.False(string.IsNullOrWhiteSpace(feature.Test));
        });
        Assert.Throws<SettingsValidationException>(() => FeatureSelection.Defaults[PassingPercentage]);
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
