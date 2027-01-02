using System.Data;
using System.Globalization;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Privacy;

/// <summary>Use the primary's wall clock, including inside a transaction started before midnight.</summary>
public static class PrivacyNoticeClock
{
    public static async Task<DateTime> ReadAsync(RefTestManagementContext db, CancellationToken ct,
        TimeProvider? clock = null)
    {
        if (clock is not null && clock != TimeProvider.System)
            return clock.GetUtcNow().UtcDateTime;

        var connection = db.Database.GetDbConnection();
        var open = connection.State != ConnectionState.Open;
        if (open) await db.Database.OpenConnectionAsync(ct);
        try
        {
            await using var command = connection.CreateCommand();
            command.Transaction = db.Database.CurrentTransaction?.GetDbTransaction();
            command.CommandText = db.Database.ProviderName switch
            {
                "Microsoft.EntityFrameworkCore.Sqlite" => "SELECT strftime('%Y-%m-%dT%H:%M:%fZ','now')",
                "Microsoft.EntityFrameworkCore.SqlServer" => "SELECT SYSUTCDATETIME()",
                "Npgsql.EntityFrameworkCore.PostgreSQL" => "SELECT clock_timestamp() AT TIME ZONE 'UTC'",
                "MySql.EntityFrameworkCore" => "SELECT UTC_TIMESTAMP(6)",
                _ => throw new InvalidOperationException("Unsupported publication clock.")
            };
            return await command.ExecuteScalarAsync(ct) switch
            {
                DateTime instant => DateTime.SpecifyKind(instant, DateTimeKind.Utc),
                string value when DateTime.TryParseExact(value, "yyyy-MM-dd'T'HH:mm:ss.fff'Z'",
                    CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                    out var instant) => instant,
                _ => throw new InvalidOperationException("Publication clock unavailable.")
            };
        }
        finally
        {
            if (open) await db.Database.CloseConnectionAsync();
        }
    }
}
