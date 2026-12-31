using Handball.Belgium.RefTestManagement.Application.Abstractions;

namespace Handball.Belgium.RefTestManagement.Application.Settings;

/// <summary>
/// A fresh decision boundary. Unlike the operation-scoped defaults reader this never reuses a
/// previous result. One command shares its returned snapshot. Each event and send reads again.
/// </summary>
public sealed class FeatureAccess(ISettingsStore store,
    Func<SettingsSnapshot, CancellationToken, Task<SettingsHostStatus>> status) : ISettingsReader
{
    public const string Disabled = "FEATURE_DISABLED";
    public const string Unavailable = "SETTINGS_UNAVAILABLE";

    public async Task<SettingsSnapshot> ReadAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        try
        {
            var snapshot = await store.ReadAsync(ct);
            var inventory = await status(snapshot, ct);
            ct.ThrowIfCancellationRequested();
            // The throughput restart indicator is informational. A missing, conflicting or
            // unobserved host cannot attest to the feature defaults or deployment locks.
            if (inventory.CanEdit && !inventory.Drift)
                return snapshot;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            // Provider details and malformed stored values must never reach callers or logs.
        }
        throw new SettingsValidationException(Unavailable);
    }

    /// <summary>For protected work with optional side effects only. Unknown state never opts in.</summary>
    public async Task<SettingsSnapshot?> TryReadAsync(CancellationToken ct)
    {
        try
        {
            return await ReadAsync(ct);
        }
        catch (SettingsValidationException) when (!ct.IsCancellationRequested)
        {
            return null;
        }
    }

    public static void Require(FeatureSelection selection, params ReadOnlySpan<SettingId> required)
    {
        foreach (var id in required)
            if (!selection.Available(id))
                throw new SettingsValidationException(Disabled, id);
    }
}
