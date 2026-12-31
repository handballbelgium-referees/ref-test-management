using Handball.Belgium.RefTestManagement.Application.Settings;

namespace Handball.Belgium.RefTestManagement.Application.Abstractions;

public interface ISettingsStore
{
    Task<SettingsSnapshot> ReadAsync(CancellationToken ct);
    Task<SettingsSnapshot> CommitAsync(long expectedRevision, IReadOnlyList<SettingsChange> changes, CancellationToken ct);
}

/// <summary>Optional operational estimates, deliberately separate from settings reads and writes.</summary>
public interface ISettingsQueueReader
{
    Task<IReadOnlyList<FeatureQueueCount>> ReadQueueCountsAsync(CancellationToken ct);
}

/// <summary>
/// Run the final review against the same revision and recomputed candidate used for the atomic write.
/// A failed review must not stage changes or raise an audit event.
/// </summary>
public interface IReviewedSettingsStore : ISettingsStore
{
    Task<SettingsSnapshot> CommitReviewedAsync(long expectedRevision, IReadOnlyList<SettingsChange> changes,
        Func<SettingsSnapshot, SettingsSnapshot, CancellationToken, Task> review, CancellationToken ct);
}
