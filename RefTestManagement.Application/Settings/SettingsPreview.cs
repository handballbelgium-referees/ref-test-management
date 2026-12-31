namespace Handball.Belgium.RefTestManagement.Application.Settings;

/// <summary>Internal review state. Only the approved projection is returned to the editor.</summary>
public sealed record SettingsPreview(SettingsSnapshot Current, SettingsSnapshot Projected,
    string Confirmation, DateTime ExpiresAtUtc)
{
    public override string ToString() => nameof(SettingsPreview);
}
