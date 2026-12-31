using Handball.Belgium.RefTestManagement.Api.Graphql.ReadModels;
using Handball.Belgium.RefTestManagement.Application.Settings;

namespace Handball.Belgium.RefTestManagement.Api.Graphql.Mutations.Settings;

public sealed record ReviewedSettingDto(SettingId Id, SettingOperation Operation,
    SettingValueDto Current, SettingValueDto? Requested, SettingValueDto Projected,
    SettingSource Source, SettingImpact Impact, SettingConsumer Consumer, bool PinsInheritedValue);

public sealed record PreviewApplicationSettingsPayload(string? Confirmation, DateTime? ExpiresAtUtc,
    ReviewedSettingDto[] Changes, string? ErrorCode, SettingId? ErrorId)
{
    internal static PreviewApplicationSettingsPayload From(SettingsPreview preview, SettingsChange[] changes)
    {
        var projected = preview.Projected;
        ReviewedSettingDto Describe(SettingsChange change)
        {
            var id = change.Id;
            var definition = SettingCatalog.Get(id);
            var proposed = projected.Values.Get(id);
            var baseline = projected.Baseline.Values.Get(id);
            var equal = proposed.Languages is { } languages && baseline.Languages is { } inherited
                ? languages.SequenceEqual(inherited) : proposed == baseline;
            return new(id, change.Value == null ? SettingOperation.Reset : SettingOperation.Set,
                SettingValueDto.From(preview.Current.Values.Get(id)),
                change.Value == null ? null : SettingValueDto.From(change.Value), SettingValueDto.From(proposed),
                projected.Source(id), SettingEntryDto.ImpactOf(definition), definition.Consumer, change.Value != null && equal);
        }

        return new(preview.Confirmation, preview.ExpiresAtUtc, [.. changes.Select(Describe)], null, null);
    }
}

public sealed record ApplyApplicationSettingsPayload(string? Revision, string? ErrorCode, SettingId? ErrorId);
