using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Microsoft.Extensions.Logging;

namespace Handball.Belgium.RefTestManagement.Infrastructure.Logging;

internal enum MailSignal { NotConfigured, Accepted, AlreadyAccepted, ReportSent, DecisionSent }

/// <summary>
/// Fixed progress events for both hosts. Logs can outlive erasure, so identifiers, masked
/// addresses, credentials and provider text never enter these templates. Failures use
/// <see cref="OperationalDiagnostic"/> separately from these progress signals.
/// </summary>
public static partial class ServiceLoggerMessages
{
    internal static void LogMail(ILogger logger, MailSignal signal, int refTestCount = 0)
    {
        try
        {
            switch (signal)
            {
                case MailSignal.NotConfigured: LogApiKeyNotConfigured(logger); break;
                case MailSignal.Accepted: LogEmailSentSuccessfully(logger); break;
                case MailSignal.AlreadyAccepted: LogEmailAlreadyDelivered(logger); break;
                case MailSignal.ReportSent: LogReportEmailSent(logger); break;
                case MailSignal.DecisionSent when refTestCount > 0:
                    LogApprovalDecisionEmailSent(logger, refTestCount);
                    break;
            }
        }
        catch (Exception)
        {
            // A failed logger must never change provider evidence or cause a second send.
        }
    }

    [LoggerMessage(LogLevel.Warning, "API key not configured. Email not sent.")]
    private static partial void LogApiKeyNotConfigured(ILogger logger);

    // The invitation token is a bearer credential. Neither it nor the test URL, subject,
    // recipient or content can be included in the provider acknowledgement.
    [LoggerMessage(LogLevel.Information, "Email sent successfully")]
    private static partial void LogEmailSentSuccessfully(ILogger logger);

    [LoggerMessage(LogLevel.Information, "Email was already handed to the provider by an earlier attempt of this job")]
    private static partial void LogEmailAlreadyDelivered(ILogger logger);

    [LoggerMessage(LogLevel.Information, "Report email sent")]
    private static partial void LogReportEmailSent(ILogger logger);

    [LoggerMessage(LogLevel.Information, "Approval decision email sent for {refTestCount} RefTest(s)")]
    private static partial void LogApprovalDecisionEmailSent(ILogger logger, int refTestCount);

    private static bool IsService(string name) =>
        name is "BackgroundJobService" or "RefTestExpirationService" or "AuditLogCleanupService";

    private static bool IsResource(string name) => name is "Jobs" or "AuditLogs";

    private static void Observe(Action write)
    {
        try { write(); }
        catch (Exception)
        {
            // Even IsEnabled can throw. Logging after a save or a handoff must never trigger a retry.
        }
    }

    public static void LogServiceStarting(ILogger logger, string serviceName)
    {
        if (IsService(serviceName))
            Observe(() => Signals.LogServiceStarting(logger, serviceName));
    }

    public static void LogServiceStopping(ILogger logger, string serviceName)
    {
        if (IsService(serviceName))
            Observe(() => Signals.LogServiceStopping(logger, serviceName));
    }

    public static void LogProcessingJob(ILogger logger, JobType jobType, int attempt, int maxAttempts)
    {
        if (Enum.IsDefined(jobType) && attempt is >= 1 and <= 1_000_000 && maxAttempts is >= 1 and <= 1_000_000)
            Observe(() => Signals.LogProcessingJob(logger, jobType, attempt, maxAttempts));
    }

    public static void LogJobCompleted(ILogger logger, JobType jobType)
    {
        if (Enum.IsDefined(jobType))
            Observe(() => Signals.LogJobCompleted(logger, jobType));
    }

    public static void LogJobEnqueued(ILogger logger, JobType jobType)
    {
        if (Enum.IsDefined(jobType))
            Observe(() => Signals.LogJobEnqueued(logger, jobType));
    }

    public static void LogJobsFound(ILogger logger, int count)
    {
        if (count >= 0)
            Observe(() => Signals.LogJobsFound(logger, count));
    }

    public static void LogNoJobsAvailable(ILogger logger) =>
        Observe(() => Signals.LogNoJobsAvailable(logger));

    public static void LogCancelledJobs(ILogger logger, int count)
    {
        if (count >= 0)
            Observe(() => Signals.LogCancelledJobs(logger, count));
    }

    public static void LogCancelledResults(ILogger logger, int count)
    {
        if (count >= 0)
            Observe(() => Signals.LogCancelledResults(logger, count));
    }

    public static void LogNoPotentiallyExpiredTests(ILogger logger) =>
        Observe(() => Signals.LogNoPotentiallyExpiredTests(logger));

    public static void LogCheckingExpiredTests(ILogger logger, int count)
    {
        if (count >= 0)
            Observe(() => Signals.LogCheckingExpiredTests(logger, count));
    }

    public static void LogEnqueuedExpirationJobs(ILogger logger, int count)
    {
        if (count >= 0)
            Observe(() => Signals.LogEnqueuedExpirationJobs(logger, count));
    }

    public static void LogPrivacyRetentionErased(ILogger logger, int count)
    {
        if (count >= 0)
            Observe(() => Signals.LogPrivacyRetentionErased(logger, count));
    }

    public static void LogPrivacyRetentionRepaired(ILogger logger, int count)
    {
        if (count >= 0)
            Observe(() => Signals.LogPrivacyRetentionRepaired(logger, count));
    }

    public static void LogCleanupStarting(ILogger logger, string resourceType, int retentionDays)
    {
        if (IsResource(resourceType) && retentionDays >= 0)
            Observe(() => Signals.LogCleanupStarting(logger, resourceType, retentionDays));
    }

    public static void LogCleanupCompleted(ILogger logger, string resourceType, int count)
    {
        if (IsResource(resourceType) && count >= 0)
            Observe(() => Signals.LogCleanupCompleted(logger, resourceType, count));
    }

    public static void LogCleanupBatchLimitReached(ILogger logger, string resourceType, int count)
    {
        if (IsResource(resourceType) && count >= 0)
            Observe(() => Signals.LogCleanupBatchLimitReached(logger, resourceType, count));
    }

    public static void LogNoReportRecipients(ILogger logger) =>
        Observe(() => Signals.LogNoReportRecipients(logger));

    public static void LogSendingReportEmail(ILogger logger, int count)
    {
        if (count >= 0)
            Observe(() => Signals.LogSendingReportEmail(logger, count));
    }

    public static void LogApprovalNotificationSent(ILogger logger, int approverCount, int refTestCount)
    {
        if (approverCount >= 0 && refTestCount >= 0)
            Observe(() => Signals.LogApprovalNotificationSent(logger, approverCount, refTestCount));
    }

    private static partial class Signals
    {
        [LoggerMessage(LogLevel.Information, "Service {serviceName} is starting")]
        internal static partial void LogServiceStarting(ILogger logger, string serviceName);

        [LoggerMessage(LogLevel.Information, "Service {serviceName} is stopping")]
        internal static partial void LogServiceStopping(ILogger logger, string serviceName);

        [LoggerMessage(LogLevel.Information, "Processing job of type {jobType} (attempt {attempt}/{maxAttempts})")]
        internal static partial void LogProcessingJob(ILogger logger, JobType jobType, int attempt, int maxAttempts);

        [LoggerMessage(LogLevel.Information, "Successfully completed job of type {jobType}")]
        internal static partial void LogJobCompleted(ILogger logger, JobType jobType);

        [LoggerMessage(LogLevel.Information, "Enqueued {jobType} job")]
        internal static partial void LogJobEnqueued(ILogger logger, JobType jobType);

        [LoggerMessage(LogLevel.Information, "Found {count} jobs to process")]
        internal static partial void LogJobsFound(ILogger logger, int count);

        [LoggerMessage(LogLevel.Debug, "No jobs available for processing")]
        internal static partial void LogNoJobsAvailable(ILogger logger);

        [LoggerMessage(LogLevel.Information, "Canceled {count} pending job(s)")]
        internal static partial void LogCancelledJobs(ILogger logger, int count);

        [LoggerMessage(LogLevel.Information, "Canceled {count} pending result email job(s)")]
        internal static partial void LogCancelledResults(ILogger logger, int count);

        [LoggerMessage(LogLevel.Debug, "No potentially expired RefTests found")]
        internal static partial void LogNoPotentiallyExpiredTests(ILogger logger);

        [LoggerMessage(LogLevel.Information, "Checking {count} potentially expired RefTests")]
        internal static partial void LogCheckingExpiredTests(ILogger logger, int count);

        [LoggerMessage(LogLevel.Information, "Enqueued {count} RefTest expiration jobs")]
        internal static partial void LogEnqueuedExpirationJobs(ILogger logger, int count);

        [LoggerMessage(LogLevel.Information, "Erased {count} RefTest records that exceeded privacy retention")]
        internal static partial void LogPrivacyRetentionErased(ILogger logger, int count);

        [LoggerMessage(LogLevel.Information, "Repaired residual rejection data on {count} already-anonymized RefTests")]
        internal static partial void LogPrivacyRetentionRepaired(ILogger logger, int count);

        [LoggerMessage(LogLevel.Information, "Running cleanup for {resourceType} - removing items older than {retentionDays} days")]
        internal static partial void LogCleanupStarting(ILogger logger, string resourceType, int retentionDays);

        [LoggerMessage(LogLevel.Information, "Cleanup completed for {resourceType} - removed {count} items")]
        internal static partial void LogCleanupCompleted(ILogger logger, string resourceType, int count);

        [LoggerMessage(LogLevel.Information, "Cleanup for {resourceType} hit its per-run limit after {count} items - the remainder is processed on the next run")]
        internal static partial void LogCleanupBatchLimitReached(ILogger logger, string resourceType, int count);

        [LoggerMessage(LogLevel.Warning, "No recipient emails configured for reports")]
        internal static partial void LogNoReportRecipients(ILogger logger);

        [LoggerMessage(LogLevel.Debug, "Sending report email to {count} recipients")]
        internal static partial void LogSendingReportEmail(ILogger logger, int count);

        [LoggerMessage(LogLevel.Information, "Approval notification sent to {approverCount} approver(s) for {refTestCount} RefTest(s)")]
        internal static partial void LogApprovalNotificationSent(ILogger logger, int approverCount, int refTestCount);
    }
}
