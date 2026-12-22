namespace Handball.Belgium.RefTestManagement.Domain.Jobs;

/// <summary>Short-lived deduplication marker. No request bodies, tokens or response DTOs.</summary>
public sealed class OperationReceipt
{
    public required string Id { get; init; }
    public required string Fingerprint { get; init; }
    public required DateTime ExpiresAt { get; init; }
    public required string Outcome { get; init; }
}
