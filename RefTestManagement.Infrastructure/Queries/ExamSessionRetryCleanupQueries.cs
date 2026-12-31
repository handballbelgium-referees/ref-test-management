using Handball.Belgium.RefTestManagement.Domain.ExamSessions;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Queries;

/// <summary>Shared, database-translatable selection for failed roster entries without a RefTest.</summary>
public static class ExamSessionRetryCleanupQueries
{
    /// <summary>Cooldowns restrict retries, never the ability to withdraw.</summary>
    public static IQueryable<ExamSessionEntry> ForMailbox(IQueryable<ExamSessionEntry> entries, byte[] lookupKey) =>
        entries.Where(entry => entry.EmailLookupKey == lookupKey
            && entry.Disposition == ExamEntryDisposition.Active
            && entry.Failure != null && entry.ProtectedMatch != null);

    public static IQueryable<ExamSessionEntry> DueForCleanup(IQueryable<ExamSessionEntry> entries, DateTime now) =>
        entries.Where(entry => entry.RetryExpiresAtUtc <= now && entry.ProtectedMatch != null)
            .OrderBy(entry => entry.RetryExpiresAtUtc)
            .ThenBy(entry => entry.Id);
}
