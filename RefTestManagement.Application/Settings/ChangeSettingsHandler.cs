using System.Security.Cryptography;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Application.Abstractions;

namespace Handball.Belgium.RefTestManagement.Application.Settings;

/// <summary>Review and commit an installation-wide batch using the host's data protector and live grants.</summary>
public sealed class ChangeSettingsHandler(
    ISettingsStore store, TimeProvider clock, string actor, Func<CancellationToken, Task<bool>> authorize,
    Func<string, string> protect, Func<string, string> unprotect,
    Func<SettingsSnapshot, CancellationToken, Task<SettingsHostStatus>> status)
{
    private static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(5);
    private sealed record Ticket(DateTime ExpiresAtUtc, byte[] Binding);

    public async Task<SettingsPreview> PreviewAsync(long revision, IReadOnlyList<SettingsChange> changes,
        CancellationToken ct)
    {
        await RequireAccessAsync(ct);
        var actions = Normalize(revision, changes);
        var current = await SafeAsync(() => store.ReadAsync(ct), ct);
        if (revision != current.Revision)
            throw new SettingsValidationException("STALE");
        await RequireHealthyHostsAsync(current, ct);
        var next = SettingsResolver.Apply(current, actions);
        if (SettingsCommit.Differences(current, next).Count == 0)
            throw new SettingsValidationException("NO_CHANGE");

        var impact = FeatureImpact.Changes(current.Values.Features, next.Values.Features, actions);
        var queues = impact.Any(change => change.After.QueueId.HasValue)
            ? await FeatureQueues.ObserveAsync(store, clock, ct) : null;
        var expires = clock.GetUtcNow().UtcDateTime.Add(Lifetime);
        var ticket = new Ticket(expires, Bind(current, next, actions, impact));
        string confirmation;
        try
        {
            confirmation = protect(JsonSerializer.Serialize(ticket));
        }
        catch (Exception)
        {
            throw new SettingsValidationException("SETTINGS_UNAVAILABLE");
        }
        var projected = next with
        {
            Revision = revision + 1,
            LastReportPauseRevision = SettingsCommit.PausesReports(current, next)
                ? revision + 1 : current.LastReportPauseRevision
        };
        return new SettingsPreview(current, projected, confirmation, expires) { FeatureChanges = impact, Queues = queues };
    }

    public async Task<SettingsSnapshot> ApplyAsync(long revision, IReadOnlyList<SettingsChange> changes,
        string confirmation, CancellationToken ct)
    {
        await RequireAccessAsync(ct);
        var actions = Normalize(revision, changes);
        var ticket = ReadTicket(confirmation);
        if (store is not IReviewedSettingsStore reviewedStore)
            throw new SettingsValidationException("SETTINGS_UNAVAILABLE");

        return await SafeAsync(() => reviewedStore.CommitReviewedAsync(revision, actions, ReviewAsync, ct), ct);

        async Task ReviewAsync(SettingsSnapshot current, SettingsSnapshot next, CancellationToken token)
        {
            await RequireAccessAsync(token);
            // A worker lease or the preview itself may expire during the live grant lookup.
            await RequireHealthyHostsAsync(current, token);
            if (clock.GetUtcNow().UtcDateTime >= ticket.ExpiresAtUtc)
                throw new SettingsValidationException("EXPIRED");
            var impact = FeatureImpact.Changes(current.Values.Features, next.Values.Features, actions);
            if (!CryptographicOperations.FixedTimeEquals(ticket.Binding, Bind(current, next, actions, impact)))
                throw new SettingsValidationException("INVALID_PREVIEW");
            if (SettingsCommit.Differences(current, next).Count == 0)
                throw new SettingsValidationException("NO_CHANGE");
        }
    }

    private async Task RequireAccessAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        bool granted;
        try
        {
            granted = !string.IsNullOrWhiteSpace(actor) && await authorize(ct);
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            throw new SettingsValidationException("FORBIDDEN");
        }
        if (!granted)
            throw new SettingsValidationException("FORBIDDEN");
    }

    private async Task RequireHealthyHostsAsync(SettingsSnapshot current, CancellationToken ct)
    {
        var hosts = await SafeAsync(() => status(current, ct), ct);
        if (!hosts.CanEdit || hosts.Drift)
            throw new SettingsValidationException("HOSTS");
    }

    private static SettingsChange[] Normalize(long revision, IReadOnlyList<SettingsChange> changes)
    {
        if (revision is < 0 or long.MaxValue)
            throw new SettingsValidationException("STALE");
        if (changes is null || changes.Count == 0)
            throw new SettingsValidationException("EMPTY");
        if (changes.Count > Enum.GetValues<SettingId>().Length || changes.Any(item => item is null))
            throw new SettingsValidationException("TYPE");
        // Action order is immaterial. The order inside an enabled-language selection is significant.
        return [.. changes.OrderBy(change => change.Id)];
    }

    private Ticket ReadTicket(string confirmation)
    {
        if (confirmation is not { Length: > 0 and <= 4096 })
            throw new SettingsValidationException("INVALID_PREVIEW");
        try
        {
            var ticket = JsonSerializer.Deserialize<Ticket>(unprotect(confirmation));
            if (ticket is { Binding.Length: 32, ExpiresAtUtc.Kind: DateTimeKind.Utc })
                return ticket;
        }
        catch (Exception)
        {
            // Protection and deserialization failures must never surface the submitted material.
        }
        throw new SettingsValidationException("INVALID_PREVIEW");
    }

    // The protected ticket carries only a digest and expiry. No actor, submitted values or raw host options.
    private byte[] Bind(SettingsSnapshot current, SettingsSnapshot next, SettingsChange[] actions,
        IReadOnlyList<FeatureChange> impact) =>
        SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            Scope = "ApplicationSettings.v2", Actor = actor, current.Revision,
            CatalogVersion = FeatureCatalog.Version, current.LastReportPauseRevision,
            // Operational estimates can change between preview and save. Only stable consequences are bound.
            Impact = impact,
            Installation = SettingsHostStatus.Marker(current.Baseline),
            Saved = current.Overrides.OrderBy(entry => entry.Key),
            Actions = actions, Projected = next.Values
        }));

    private static async Task<T> SafeAsync<T>(Func<Task<T>> operation, CancellationToken ct)
    {
        try
        {
            return await operation();
        }
        catch (SettingsValidationException)
        {
            throw;
        }
        catch (Exception) when (!ct.IsCancellationRequested)
        {
            throw new SettingsValidationException("SETTINGS_UNAVAILABLE");
        }
    }
}
