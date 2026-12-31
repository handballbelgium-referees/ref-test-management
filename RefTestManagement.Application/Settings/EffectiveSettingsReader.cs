using Handball.Belgium.RefTestManagement.Application.Abstractions;

namespace Handball.Belgium.RefTestManagement.Application.Settings;

public sealed class EffectiveSettingsReader(ISettingsStore store) : ISettingsReader
{
    private readonly Lock _gate = new();
    private Task<SettingsSnapshot>? _pending;

    public Task<SettingsSnapshot> ReadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
            return _pending ??= store.ReadAsync(ct);
    }
}
