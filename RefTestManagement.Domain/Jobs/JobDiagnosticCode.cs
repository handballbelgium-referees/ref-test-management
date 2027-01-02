namespace Handball.Belgium.RefTestManagement.Domain.Jobs;

/// <summary>Exact values permitted in the nullable job failure column. Never infer a reason from free text.</summary>
public static class JobDiagnosticCode
{
    public const string DependencyUnavailable = "DEPENDENCY_UNAVAILABLE";
    public const string DependencyTimeout = "DEPENDENCY_TIMEOUT";
    public const string ConcurrencyConflict = "CONCURRENCY_CONFLICT";
    public const string PersistenceFailed = "PERSISTENCE_FAILED";
    public const string WriteUnconfirmed = "WRITE_UNCONFIRMED";
    public const string MailRejected = "MAIL_REJECTED";
    public const string MailFailed = "MAIL_FAILED";
    public const string DispatchUncertain = "DISPATCH_UNCERTAIN";
    public const string ReportReissueRequired = "REPORT_REISSUE_REQUIRED";
    public const string DeliveryObsolete = "DELIVERY_OBSOLETE";
    public const string ResultIncomplete = "RESULT_INCOMPLETE";
    public const string PayloadInvalid = "PAYLOAD_INVALID";
    public const string ReportUnbound = "REPORT_UNBOUND";
    public const string ResultUnbound = "RESULT_UNBOUND";
    public const string HandlerUnavailable = "HANDLER_UNAVAILABLE";
    public const string LeaseExhausted = "LEASE_EXHAUSTED";
    public const string JobFailed = "JOB_FAILED";
    public const string JobCancelled = "JOB_CANCELLED";
    public const string JobSuperseded = "JOB_SUPERSEDED";
    public const string LegacyReview = "LEGACY_REVIEW";
    public const string VerificationFailed = "VERIFICATION_FAILED";
    public const string ExportFailed = "EXPORT_FAILED";
    public const string ExportLimit = "EXPORT_LIMIT";
    public const string PrivacyProcessingFailed = "PRIVACY_PROCESSING_FAILED";
    public const string PrivacyReviewRequired = "PRIVACY_REVIEW_REQUIRED";
    public const string RetentionFailed = "RETENTION_FAILED";
    public const string QuestionsUnavailable = "QUESTIONS_UNAVAILABLE";
    public const string ScoringUnavailable = "SCORING_UNAVAILABLE";
    public const string CleanupFailed = "CLEANUP_FAILED";

    public static bool IsKnown(string? value) => value is
        DependencyUnavailable or DependencyTimeout or ConcurrencyConflict or
        PersistenceFailed or WriteUnconfirmed or MailRejected or
        MailFailed or DispatchUncertain or ReportReissueRequired or
        DeliveryObsolete or ResultIncomplete or PayloadInvalid or
        ReportUnbound or ResultUnbound or HandlerUnavailable or
        LeaseExhausted or JobFailed or JobCancelled or
        JobSuperseded or LegacyReview or VerificationFailed or
        ExportFailed or ExportLimit or PrivacyProcessingFailed or
        PrivacyReviewRequired or RetentionFailed or QuestionsUnavailable or
        ScoringUnavailable or CleanupFailed;

    /// <summary>For a transition that requires a diagnostic. Success clears the column separately.</summary>
    public static string Normalize(string? value, string fallback = JobFailed) =>
        IsKnown(value) ? value! : IsKnown(fallback) ? fallback : JobFailed;
}
