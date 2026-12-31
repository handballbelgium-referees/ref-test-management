using System.Collections.Immutable;
using System.Text.Json.Serialization;
using Handball.Belgium.RefTestManagement.Domain.RefTests;

namespace Handball.Belgium.RefTestManagement.Application.Settings;

/// <summary>One typed setting. There is deliberately no free-form text or raw JSON option.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record SettingValue(int? Number = null, bool? Flag = null, PublicationMode? Mode = null,
    ImmutableArray<string>? Languages = null);

/// <summary>A null value removes the override, including an override equal to the current inherited value.</summary>
public sealed record SettingsChange(SettingId Id, SettingValue? Value);

public sealed class SettingsValidationException(string code, SettingId? id = null) : InvalidOperationException(code)
{
    public string Code { get; } = code;
    public SettingId? Id { get; } = id;
}
