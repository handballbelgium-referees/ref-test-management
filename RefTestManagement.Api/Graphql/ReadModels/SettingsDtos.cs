using System.Globalization;
using Handball.Belgium.RefTestManagement.Application.Settings;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;

/// <summary>Separate output shapes prevent a configuration object or an arbitrary value reaching the schema.</summary>
public sealed record SettingValueDto(int? Number, bool? Flag, PublicationMode? Mode, string[]? Languages)
{
    internal static SettingValueDto From(SettingValue value) =>
        new(value.Number, value.Flag, value.Mode, value.Languages?.ToArray());
}

public enum SettingImpact { NewExams, NewDeliveries, NextLoad, Restart, External, Feature }

public sealed record FeatureStateDto(string Subgroup, bool Configured, bool Available, SettingId[] Requires,
    SettingId[] AnyOf, SettingId[] BlockedBy, FeatureImpactKind Timing, ExistingExamEffect Existing,
    QueueEffect Queue, SettingId? QueueId)
{
    internal static FeatureStateDto From(FeatureDefinition definition, FeatureImpact impact) =>
        new(definition.Group, impact.Configured, impact.Available, [.. definition.Requires], [.. definition.AnyOf],
            [.. impact.BlockedBy], definition.Impact, impact.Existing, impact.Queue, impact.QueueId);
}

public sealed record SettingEntryDto(string Key, string Group, SettingAccess Access, SettingConsumer Consumer,
    SettingId? Id, SettingKind Kind, int? Minimum, int? Maximum, string? Unit, SettingImpact Impact,
    SettingSource? Source, SettingSource? InheritedSource, bool HasOverride,
    SettingValueDto? Effective, SettingValueDto? Inherited)
{
    public FeatureStateDto? Feature { get; init; }

    internal static SettingImpact ImpactOf(SettingDefinition definition) => definition switch
    {
        { Id: { } id } when FeatureCatalog.IsFeature(id) => SettingImpact.Feature,
        { Access: SettingAccess.Restart } => SettingImpact.Restart,
        { Id: SettingId.EnabledLanguages } => SettingImpact.NextLoad,
        { Id: SettingId.ScheduledDelayMinutes } => SettingImpact.NewDeliveries,
        { Access: SettingAccess.Live } => SettingImpact.NewExams,
        _ => SettingImpact.External
    };

    internal static SettingEntryDto From(SettingDefinition definition, SettingsSnapshot snapshot)
    {
        var id = definition.Id;
        var feature = id.HasValue && FeatureCatalog.IsFeature(id.Value) ? FeatureCatalog.Get(id.Value) : null;
        return new(definition.Key, definition.Group, definition.Access, definition.Consumer, id,
            definition.Kind, definition.Minimum, definition.Maximum, definition.Unit, ImpactOf(definition),
            id.HasValue ? snapshot.Source(id.Value) : null,
            id.HasValue ? snapshot.Baseline.Sources.GetValueOrDefault(id.Value, SettingSource.Code) : null,
            id.HasValue && snapshot.Overrides.ContainsKey(id.Value),
            id.HasValue ? SettingValueDto.From(snapshot.Values.Get(id.Value)) :
                definition.Access == SettingAccess.Fixed ? SettingValueDto.From(new(1)) : null,
            id.HasValue ? SettingValueDto.From(snapshot.Baseline.Values.Get(id.Value)) : null)
        {
            Feature = feature == null ? null : FeatureStateDto.From(feature, FeatureImpact.Describe(feature, snapshot.Values.Features))
        };
    }
}

public sealed record ApplicationSettingsDto(string Revision, string RequiredLanguage,
    SettingEntryDto[] Entries, SettingsHostStatus Hosts)
{
    public FeatureQueues? Queues { get; init; }

    internal static ApplicationSettingsDto From(SettingsSnapshot snapshot, SettingsHostStatus hosts) =>
        new(snapshot.Revision.ToString(CultureInfo.InvariantCulture), snapshot.Baseline.PhraseLanguage,
            [.. SettingCatalog.All.Select(d => SettingEntryDto.From(d, snapshot))], hosts);
}
