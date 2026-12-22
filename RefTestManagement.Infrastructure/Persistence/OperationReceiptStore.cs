using System.Security.Cryptography;
using System.Text.Json;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Microsoft.EntityFrameworkCore;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Persistence;

/// <summary>
/// A logical write and its marker share a SaveChanges transaction. The primary key also
/// serializes competing first submissions. A duplicate-key failure rolls back the loser.
/// </summary>
public sealed class OperationReceiptStore(RefTestManagementContext context, string id, string fingerprint, DateTime expiresAt)
{
    public static string Digest<T>(T value) =>
        Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(value)));

    public OperationReceiptStore ForTarget(Guid target) =>
        new(context, Digest(new { id, target }), fingerprint, expiresAt);

    public Task<OperationReceipt?> ReadAsync(CancellationToken ct) =>
        context.OperationReceipts.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id, ct);

    public bool Matches(OperationReceipt receipt) => receipt.Fingerprint == fingerprint;

    public void Stage(string outcome) => context.OperationReceipts.Add(new OperationReceipt
    {
        Id = id, Fingerprint = fingerprint, ExpiresAt = expiresAt, Outcome = outcome
    });
}
