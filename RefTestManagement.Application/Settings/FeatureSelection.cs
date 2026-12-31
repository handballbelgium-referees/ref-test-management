namespace Handball.Belgium.RefTestManagement.Application.Settings;

/// <summary>
/// Immutable, structurally comparable selection in catalog order. Only named overrides are persisted.
/// The ordered value binds all effective choices into the host and preview fingerprints.
/// </summary>
public sealed record FeatureSelection
{
    public static FeatureSelection Defaults { get; } =
        new(new string(FeatureCatalog.All.Select(f => f.DefaultEnabled ? '1' : '0').ToArray()));

    private FeatureSelection(string ordered) => Ordered = ordered;

    public string Ordered { get; }
    public bool this[SettingId id] => Ordered[FeatureCatalog.Position(id)] == '1';

    public FeatureSelection With(SettingId id, bool enabled)
    {
        if (this[id] == enabled) return this;
        var flags = Ordered.ToCharArray();
        flags[FeatureCatalog.Position(id)] = enabled ? '1' : '0';
        return new FeatureSelection(new string(flags));
    }
}
