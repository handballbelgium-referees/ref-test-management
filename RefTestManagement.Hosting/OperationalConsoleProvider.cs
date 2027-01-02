using System.Globalization;
using Handball.Belgium.RefTestManagement.Domain.Jobs;
using Handball.Belgium.RefTestManagement.Infrastructure.Logging;

namespace Handball.Belgium.RefTestManagement.Hosting;

/// <summary>
/// Writes a fresh, bounded record. Neither a logger's formatter nor the host's scope provider
/// participates in console output, including when a framework category is enabled at Trace.
/// </summary>
internal sealed class OperationalConsoleProvider(HostRole role, TextWriter output, TextWriter error) : ILoggerProvider
{
    private const string Root = "Handball.Belgium.RefTestManagement.";
    private const string Background = Root + "Hosting.BackgroundServices.";
    private const string Services = Root + "Infrastructure.Services.";
    private const string Jobs = Root + "Infrastructure.Jobs.";
    private const string Privacy = Root + "Infrastructure.Privacy.";

    public ILogger CreateLogger(string categoryName) => new ConsoleLogger(this, Source(categoryName));
    public void Dispose() { } // Writers belong to the host.

    // Keep only an exact, reviewed source name. Never trim a namespace from arbitrary input.
    private static string? Source(string category) => category switch
    {
        "Startup" or "RefTestApprovalMutations" or "RefTestCreationMutations" or "RefTestDeletionMutations" or
            "RefTestEmailMutations" or "RefTestResetMutations" or "ExamSessionMutations" => category,
        Root + "Api.Services.PrivacyChallengeRateLimiter" => "PrivacyChallengeRateLimiter",
        Root + "Api.Identity.OidcTokenRefresher" => "OidcTokenRefresher",
        Root + "Api.Services.PermissionSnapshotService" => "PermissionSnapshotService",
        Root + "Security.LivePermissionVerifier" => "LivePermissionVerifier",
        Root + "Auth0.Services.Auth0ManagementService" => "Auth0ManagementService",
        Root + "Keycloak.KeycloakPermissionSyncService" => "KeycloakPermissionSyncService",
        Background + "SettingsObservationService" => "SettingsObservationService",
        Background + "SessionPublicationService" => "SessionPublicationService",
        Background + "PermissionSyncService" => "PermissionSyncService",
        Background + "BackgroundJobService" => "BackgroundJobService",
        Background + "RefTestExpirationService" => "RefTestExpirationService",
        Background + "AuditLogCleanupService" => "AuditLogCleanupService",
        Background + "PrivacyRetentionService" => "PrivacyRetentionService",
        Background + "PrivacyWithdrawalCleanupService" => "PrivacyWithdrawalCleanupService",
        Background + "PersonalDataExportRequestCleanupService" => "PersonalDataExportRequestCleanupService",
        Background + "JobHandlers.ApprovalNotificationEmailJobHandler" => "ApprovalNotificationEmailJobHandler",
        Services + "JobEnqueueService" => "JobEnqueueService",
        Services + "EmailService" => "EmailService",
        Services + "RefTestReportService" => "RefTestReportService",
        Jobs + "ApprovalDecisionEmailJobHandler" => "ApprovalDecisionEmailJobHandler",
        Jobs + "PrivacyWithdrawalBatchJobHandler" => "PrivacyWithdrawalBatchJobHandler",
        Jobs + "ReportEmailJobHandler" => "ReportEmailJobHandler",
        Privacy + "PrivacyWithdrawalRequestService" => "PrivacyWithdrawalRequestService",
        Privacy + "PersonalDataExportRequestService" => "PersonalDataExportRequestService",
        "Microsoft.AspNetCore.Authorization.DefaultAuthorizationService" => "Authorization",
        _ => null
    };

    private sealed class ConsoleLogger(OperationalConsoleProvider sink, string? source) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => logLevel is >= LogLevel.Trace and <= LogLevel.Critical;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            try
            {
                var catalog = eventId.Id is >= 93801 and <= 93807;
                if (!IsEnabled(logLevel) || (!catalog && source is null) ||
                    state is not IReadOnlyList<KeyValuePair<string, object?>> pairs)
                    return;

                // Check provenance before even accessing Count. A lookalike state can run arbitrary
                // getters. Ordinary structured log calls also cannot mint a diagnostic reference.
                var type = state.GetType();
                if (catalog
                    ? type != typeof(LoggerMessageState) || !formatter.HasSingleTarget ||
                      formatter.Method.DeclaringType?.Assembly != typeof(OperationalDiagnostic).Assembly
                    : type != typeof(LoggerMessageState) && type.Assembly != typeof(ILogger).Assembly)
                    return;
                if (pairs.Count is < 1 or > 11)
                    return;

                var fields = new Dictionary<string, object?>(pairs.Count, StringComparer.Ordinal);
                foreach (var (key, value) in pairs)
                    if (key is not { Length: > 0 and <= 32 } || !fields.TryAdd(key, value))
                        return;
                if (fields.GetValueOrDefault("{OriginalFormat}") is not string { Length: <= 256 } template)
                    return;

                var signal = catalog
                    ? Catalog(eventId.Id, template, fields)
                    : Existing(source!, eventId.Id, template, fields);
                if (signal is not null)
                    sink.Write(logLevel, signal, source);
            }
            catch (Exception)
            {
                // A failed writer must not change a business outcome or recurse through logging.
            }
        }
    }

    private void Write(LogLevel level, string signal, string? source)
    {
        if (role is not (HostRole.Api or HostRole.Worker))
            return;
        var origin = source is null ? string.Empty : $" source={source}";
        var line = FormattableString.Invariant($"{DateTime.UtcNow:O} host={role} level={level} event={signal}{origin}");
        (level >= LogLevel.Error ? error : output).WriteLine(line);
    }

    private static readonly Dictionary<string, int> Codes = Enum.GetValues<DiagnosticCode>()
        .ToDictionary(OperationalDiagnostic.NameOf, code => (int)code / 100, StringComparer.Ordinal);

    private static string? Catalog(int id, string template, Dictionary<string, object?> fields)
    {
        var category = id switch
        {
            93801 => "runtime", 93802 => "request", 93803 => "access", 93804 => "delivery",
            93805 => "jobs", 93806 => "privacy", 93807 => "integrations", _ => null
        };
        if (fields.Count != 11 || template != "category=" + category +
            " code={Code} operation={Operation} outcome={Outcome} ref={Reference} " +
            "kind={Kind} attempt={Attempt} limit={Limit} status={Status} count={Count} durationMs={DurationMs}" ||
            fields["Code"] is not string { Length: <= 48 } code || Codes.GetValueOrDefault(code) != id ||
            Name<DiagnosticOperation>(fields["Operation"]) is not { } operation ||
            Name<DiagnosticOutcome>(fields["Outcome"]) is not { } outcome ||
            fields["Reference"] is not string { Length: 32 } reference || !Guid.TryParseExact(reference, "N", out var value))
            return null;

        var kind = Name<JobType>(fields["Kind"]);
        return $"{id} category={category} code={code} operation={operation} outcome={outcome} ref={value:N}" +
               (kind is null ? "" : $" kind={kind}") +
               Number("attempt", fields["Attempt"], 0, 1_000_000) + Number("limit", fields["Limit"], 1, 1_000_000) +
               Number("status", fields["Status"], 100, 599) + Number("count", fields["Count"]) +
               Number("durationMs", fields["DurationMs"], 0, 86_400_000);
    }

    private static string? Name<T>(object? value) where T : struct, Enum =>
        value is T typed ? Enum.GetName(typed) :
        value is string { Length: <= 48 } text && Enum.TryParse<T>(text, out var item) &&
        Enum.GetName(item) == text ? text : null;

    private static string Number(string field, object? value, int min = 0, int max = int.MaxValue) =>
        value is int n && n >= min && n <= max ? $" {field}={n.ToString(CultureInfo.InvariantCulture)}" : "";

    // Deliberately retain only aggregate, progress and security signals from older producers.
    // An event id, a category, or a plausible template alone cannot introduce a field.
    private static string? Existing(string source, int id, string template, Dictionary<string, object?> fields)
    {
        object? Field(string key) => fields.GetValueOrDefault(key);
        string Count(string key = "count") => Number("count", Field(key));
        string Status(string key) => Number("status", Field(key), 100, 599);
        string Attempt(string key) => Number("attempt", Field(key), 1, 1_000_000);
        string Job() => Name<JobType>(Field("jobType")) is { } kind ? $" kind={kind}" : "";
        string Resource() => Field("resourceType") switch { "Jobs" => " operation=Jobs", "AuditLogs" => " operation=AuditLogs", _ => "" };
        string Elapsed(string key, int max) => Field(key) is double d && d >= 0 && d <= max
            ? Number(key, (int)d) : "";

        return (source, template) switch
        {
            ("Startup", "Host ready") => "HOST_READY",
            ("Startup", "Host stopping") => "HOST_STOPPING",
            ("Startup", "Database migration completed") => "MIGRATION_COMPLETED",
            ("Startup", "GraphQL rate limiting is enabled without trusted forwarded-header peers. This is only safe for direct/local access and should not be used behind a reverse proxy.") => "UNTRUSTED_FORWARDERS",
            ("SettingsObservationService", "Settings host observation failed. Retrying on the next interval.") => "OBSERVATION_RETRY",
            ("SettingsObservationService", "Settings host observation could not be removed. Its lease will expire.") => "OBSERVATION_EXPIRING",
            ("SessionPublicationService", "Session publication check failed. A later sweep will retry.") => "PUBLICATION_RETRY",

            ("PrivacyChallengeRateLimiter", "Privacy challenge limiter dependency recovered for {Dependency} during {Operation}; duration {DurationMs} ms") =>
                Limiter("LIMITER_RECOVERED"),
            ("PrivacyChallengeRateLimiter", "Privacy challenge limiter dependency failure for {Dependency} during {Operation}; category {ErrorCategory}; duration {DurationMs} ms") =>
                Limiter("LIMITER_FAILURE"),
            ("Authorization", "Authorization failed. {Reason}") => "AUTHORIZATION_DENIED",
            ("LivePermissionVerifier", "Live permission check failed closed. Category: {FailureCategory}." or
                "Live permission check failed closed. Category: {FailureCategory}; Exception type: {ExceptionType}.") => "PERMISSION_CHECK_FAILED",
            ("PermissionSnapshotService", "Permission refresh failed; the request was denied. Category: {FailureCategory}; Exception type: {ExceptionType}; HTTP status: {HttpStatusCode}.") =>
                "PERMISSION_REFRESH_FAILED" + Status("HttpStatusCode"),
            ("OidcTokenRefresher", "Refresh token exchanged; access token renewed.") when id == 1 => "IDENTITY_RENEWED",
            ("OidcTokenRefresher", "Identity provider rejected the refresh token. Status {StatusCode}, error {Error}.") when id == 2 =>
                "IDENTITY_REJECTED" + Status("StatusCode") + (Field("Error") switch
                {
                    "invalid_grant" => " code=invalid_grant", "temporarily_unavailable" => " code=temporarily_unavailable",
                    _ => " code=unknown"
                }),
            ("PermissionSyncService", "Identity permission sync skipped because required configuration is missing") => "PERMISSION_SYNC_SKIPPED",
            ("PermissionSyncService", "Identity permission sync completed successfully") => "PERMISSION_SYNC_COMPLETED",
            ("PermissionSyncService", "Identity permission sync attempt {Attempt} failed; retrying in {DelaySeconds} seconds") =>
                "PERMISSION_SYNC_RETRY" + Attempt("Attempt") + Elapsed("DelaySeconds", 86_400),
            ("PermissionSyncService", "Identity permission sync failed after {AttemptCount} attempt(s); application will continue without syncing permissions") =>
                "PERMISSION_SYNC_FAILED" + Attempt("AttemptCount"),
            ("KeycloakPermissionSyncService", "Created missing Keycloak role {Permission} on client {ClientId}.") => "PERMISSION_REGISTERED",
            ("Auth0ManagementService", "Auth0 Management API token acquisition returned an empty token response.") => "IDENTITY_EMPTY_RESPONSE",
            ("Auth0ManagementService", "Auth0 Management API token acquisition failed; HTTP status: {HttpStatusCode}.") => "IDENTITY_TOKEN_FAILED" + Status("HttpStatusCode"),
            ("Auth0ManagementService", "Auth0 Management API permission lookup failed; HTTP status: {HttpStatusCode}.") => "IDENTITY_PERMISSIONS_FAILED" + Status("HttpStatusCode"),
            ("Auth0ManagementService", "Auth0 permission refresh failed because the account is blocked or its status response is missing; authorization will fail closed.") => "IDENTITY_DENIED",
            ("Auth0ManagementService", "Auth0 resource server not found — skipping permission sync" or "Auth0 resource server scopes were unavailable — skipping permission sync") => "PERMISSION_SYNC_SKIPPED",
            ("Auth0ManagementService", "Permission sync complete: all {Count} permission(s) already registered") => "PERMISSIONS_REGISTERED" + Count("Count"),
            ("Auth0ManagementService", "Permission sync complete: added {Added} new permission(s), {Existing} already existed") =>
                "PERMISSIONS_REGISTERED" + Number("added", Field("Added")) + Number("existing", Field("Existing")),
            ("Auth0ManagementService", "Found {Count} user(s) with permission") => "PERMISSION_MATCHES" + Count("Count"),
            ("Auth0ManagementService", "No users found with permission") => "PERMISSION_MATCHES count=0",
            ("Auth0ManagementService", "Auth0 approver discovery reached its limit of {RequestLimit} Management API requests; no partial result will be returned") =>
                "APPROVER_DISCOVERY_LIMIT" + Number("limit", Field("RequestLimit")),

            ("BackgroundJobService" or "AuditLogCleanupService" or "RefTestExpirationService", "Service {serviceName} is starting") => "SERVICE_STARTING",
            ("BackgroundJobService" or "AuditLogCleanupService" or "RefTestExpirationService", "Service {serviceName} is stopping") => "SERVICE_STOPPING",
            ("BackgroundJobService", "Found {count} jobs to process") => "JOBS_FOUND" + Count(),
            ("BackgroundJobService", "No jobs available for processing") => "JOBS_FOUND count=0",
            ("BackgroundJobService", "Processing job of type {jobType} (attempt {attempt}/{maxAttempts})" or
                "Processing job {jobId} of type {jobType} (attempt {attempt}/{maxAttempts})") =>
                "JOB_PROCESSING" + Job() + Attempt("attempt") + Number("limit", Field("maxAttempts"), 1, 1_000_000),
            ("BackgroundJobService", "Successfully completed job of type {jobType}" or "Successfully completed job {jobId} of type {jobType}") =>
                "JOB_COMPLETED" + Job(),
            ("JobEnqueueService", "Enqueued {jobType} job" or "Enqueued {jobType} job {jobId}") => "JOB_ENQUEUED" + Job(),
            ("JobEnqueueService", "Canceled {count} pending job(s)" or "Canceled {count} pending job(s) for RefTest {refTestId}") =>
                "JOBS_CANCELLED" + Count(),
            ("JobEnqueueService", "Canceled {count} pending result email job(s)" or "Canceled {count} pending result email job(s) for RefTest {refTestId}") =>
                "RESULT_JOBS_CANCELLED" + Count(),
            ("RefTestExpirationService", "Checking {count} potentially expired RefTests") => "EXPIRATION_CHECK" + Count(),
            ("RefTestExpirationService", "No potentially expired RefTests found") => "EXPIRATION_CHECK count=0",
            ("RefTestExpirationService", "Enqueued {count} RefTest expiration jobs") => "EXPIRATION_QUEUED" + Count(),
            ("BackgroundJobService" or "AuditLogCleanupService", "Running cleanup for {resourceType} - removing items older than {retentionDays} days") =>
                "CLEANUP_STARTED" + Resource() + Number("days", Field("retentionDays")),
            ("BackgroundJobService" or "AuditLogCleanupService", "Cleanup completed for {resourceType} - removed {count} items") =>
                "CLEANUP_COMPLETED" + Resource() + Count(),
            ("AuditLogCleanupService", "Cleanup for {resourceType} hit its per-run limit after {count} items - the remainder is processed on the next run") =>
                "CLEANUP_LIMIT" + Resource() + Count(),

            ("EmailService", "API key not configured. Email not sent.") => "MAIL_CONFIG_MISSING",
            ("EmailService", "Email sent successfully") => "MAIL_SENT",
            ("EmailService", "Email was already handed to the provider by an earlier attempt of this job") => "MAIL_ALREADY_SENT",
            ("EmailService", "Report email sent") => "REPORT_SENT",
            ("RefTestReportService", "No recipient emails configured for reports") => "REPORT_CONFIG_MISSING",
            ("ReportEmailJobHandler", "Sending report email to {count} recipients") => "REPORT_SENDING" + Count(),
            ("ApprovalNotificationEmailJobHandler", "No approvers found for permission '{Permission}'") => "APPROVERS_MISSING",
            ("ApprovalNotificationEmailJobHandler", "Approval notification sent to {approverCount} approver(s) for {refTestCount} RefTest(s)") =>
                "APPROVAL_SENT" + Number("approvers", Field("approverCount")) + Count("refTestCount"),
            ("ApprovalDecisionEmailJobHandler", "Approval decision email sent for {refTestCount} RefTest(s)") => "DECISION_SENT" + Count("refTestCount"),

            ("PrivacyRetentionService", "Erased {count} RefTest records that exceeded privacy retention") => "RETENTION_ERASED" + Count(),
            ("PrivacyRetentionService", "Repaired residual rejection data on {count} already-anonymized RefTests") => "RETENTION_REPAIRED" + Count(),
            ("PrivacyRetentionService", "Erased {count} expired participant group memberships") => "MEMBERSHIPS_ERASED" + Count(),
            ("PrivacyRetentionService", "Failed to clean up {count} expired participant group memberships") => "MEMBERSHIPS_FAILED" + Count(),
            ("PrivacyRetentionService", "Participant group retention pass failed") => "MEMBERSHIP_RETENTION_FAILED",
            ("PrivacyRetentionService", "Mailbox review retention pass failed") => "MAILBOX_RETENTION_FAILED",
            ("PrivacyRetentionService", "Mailbox review retention recorded {due} due, {overdue} overdue, {purged} purged, {failed} failed") =>
                "MAILBOX_RETENTION" + Number("due", Field("due")) + Number("overdue", Field("overdue")) +
                Number("purged", Field("purged")) + Number("failed", Field("failed")),
            ("PrivacyWithdrawalBatchJobHandler", "Privacy-withdrawal batch scheduled retries for {TargetCount} target(s).") =>
                "WITHDRAWAL_RETRY" + Count("TargetCount"),
            ("PrivacyWithdrawalBatchJobHandler", "Privacy-withdrawal batch exhausted retries for {TargetCount} target(s).") =>
                "WITHDRAWAL_EXHAUSTED" + Count("TargetCount"),
            ("PrivacyWithdrawalRequestService", "Privacy-withdrawal retry limit reached for {TargetCount} target(s).") =>
                "WITHDRAWAL_LIMIT" + Count("TargetCount"),
            ("PrivacyWithdrawalCleanupService", "Privacy-withdrawal cleanup failed.") => "WITHDRAWAL_CLEANUP_FAILED",
            ("PrivacyWithdrawalCleanupService", "Privacy-withdrawal reconciliation failed.") => "WITHDRAWAL_RECONCILIATION_FAILED",
            ("PrivacyWithdrawalCleanupService", "Requeued {Count} incomplete privacy-withdrawal batches") => "WITHDRAWAL_REQUEUED" + Count("Count"),
            ("PrivacyWithdrawalCleanupService", "Cleared {Count} expired privacy-withdrawal challenges") => "WITHDRAWAL_EXPIRED" + Count("Count"),
            ("PrivacyWithdrawalCleanupService", "Cleared {Count} completed privacy-withdrawal targets") => "WITHDRAWAL_CLEARED" + Count("Count"),
            ("PersonalDataExportRequestCleanupService", "Cleared {Count} expired or terminal personal-data export requests") => "EXPORTS_CLEARED" + Count("Count"),
            ("PersonalDataExportRequestCleanupService", "Personal-data export request cleanup failed.") => "EXPORT_CLEANUP_FAILED",
            ("PersonalDataExportRequestService", "Personal-data export request could not be processed.") => "EXPORT_REQUEST_FAILED",
            ("PersonalDataExportRequestService", "Personal-data export confirmation could not be processed.") => "EXPORT_CONFIRMATION_FAILED",
            _ => null
        };

        string? Limiter(string signal)
        {
            if (Field("Dependency") is not "Redis" || Field("Operation") is not ("request" or "confirmation"))
                return null;
            var operation = Field("Operation") is "request" ? "request" : "confirmation";
            var reason = Field("ErrorCategory") switch { "timeout" => " code=timeout", "redis" => " code=redis", _ => "" };
            return $"{signal} dependency=Redis operation={operation}" + reason + Elapsed("DurationMs", 86_400_000);
        }
    }
}
