using Handball.Belgium.RefTestManagement.Domain.Events;

namespace Handball.Belgium.RefTestManagement.Domain.Settings;

/// <summary>Only allowlisted operational inputs are formatted for the audit stream.</summary>
public sealed record SettingDifference(string Key, string Action, string Previous, string Current);

public sealed record ApplicationSettingsChanged(long Revision, IReadOnlyList<SettingDifference> Changes) : DomainEventBase
{
    public override string ActionName => "ApplicationSettingsChanged";
    public override object GetChanges() => new { Revision, Changes };
}
