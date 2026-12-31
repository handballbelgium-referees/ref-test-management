namespace Handball.Belgium.RefTestManagement.Infrastructure.Persistence;

/// <summary>A short-lived process lease. No network or machine identities are retained.</summary>
public sealed class SettingsHostObservation
{
    public Guid Id { get; init; }
    public required string Role { get; init; }
    public required string BaselineMarker { get; init; }
    public int CatalogVersion { get; init; }
    public int PollingIntervalSeconds { get; init; }
    public int BatchSize { get; init; }
    public DateTime LastSeenUtc { get; set; }
    public DateTime? MatchedSinceUtc { get; set; }
    public long ObservedRevision { get; set; }
}
