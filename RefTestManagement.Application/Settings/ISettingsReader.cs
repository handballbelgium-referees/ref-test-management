using Handball.Belgium.RefTestManagement.Application.Settings;

namespace Handball.Belgium.RefTestManagement.Application.Abstractions;

/// <summary>One committed, immutable configuration per operation or individual job scope.</summary>
public interface ISettingsReader
{
    Task<SettingsSnapshot> ReadAsync(CancellationToken ct);
}
