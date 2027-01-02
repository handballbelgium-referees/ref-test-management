-- SQLite | RTM-938 v1. A verified copy has zero invalid diagnostics.
-- BINARY compares the entire text. Measure bytes as BLOBs so embedded NULs count.
-- Run the whole file to count. For a separately authorized repair on an isolated
-- restore with writers stopped and the migration recorded, run only the statement
-- between the markers. Repeat the count before considering reconnection.
SELECT COUNT(*) AS "InvalidCount"
FROM "Jobs"
WHERE "ErrorMessage" IS NOT NULL
  AND NOT (
      length(CAST("ErrorMessage" AS BLOB)) BETWEEN 10 * length(CAST('A' AS BLOB))
          AND 25 * length(CAST('A' AS BLOB))
      AND "ErrorMessage" COLLATE BINARY IN (
          'DEPENDENCY_UNAVAILABLE', 'DEPENDENCY_TIMEOUT', 'CONCURRENCY_CONFLICT',
          'PERSISTENCE_FAILED', 'WRITE_UNCONFIRMED', 'MAIL_REJECTED',
          'MAIL_FAILED', 'DISPATCH_UNCERTAIN', 'REPORT_REISSUE_REQUIRED',
          'DELIVERY_OBSOLETE', 'RESULT_INCOMPLETE', 'PAYLOAD_INVALID',
          'REPORT_UNBOUND', 'RESULT_UNBOUND', 'HANDLER_UNAVAILABLE',
          'LEASE_EXHAUSTED', 'JOB_FAILED', 'JOB_CANCELLED',
          'JOB_SUPERSEDED', 'LEGACY_REVIEW', 'VERIFICATION_FAILED',
          'EXPORT_FAILED', 'EXPORT_LIMIT', 'PRIVACY_PROCESSING_FAILED',
          'PRIVACY_REVIEW_REQUIRED', 'RETENTION_FAILED', 'QUESTIONS_UNAVAILABLE',
          'SCORING_UNAVAILABLE', 'CLEANUP_FAILED'
      )
  );

/*
-- BEGIN REPAIR
UPDATE "Jobs"
SET "ErrorMessage" = CASE
    WHEN "Disposition" COLLATE BINARY = 'ReconciliationRequired' THEN 'DISPATCH_UNCERTAIN'
    WHEN "Disposition" COLLATE BINARY = 'ReissueRequired'
         AND "JobType" COLLATE BINARY = 'ReportEmail' THEN 'REPORT_REISSUE_REQUIRED'
    WHEN "Disposition" COLLATE BINARY = 'Obsolete' THEN 'DELIVERY_OBSOLETE'
    WHEN "Status" COLLATE BINARY = 'Cancelled' THEN 'JOB_CANCELLED'
    ELSE 'LEGACY_REVIEW'
END
WHERE "ErrorMessage" IS NOT NULL
  AND NOT (
      length(CAST("ErrorMessage" AS BLOB)) BETWEEN 10 * length(CAST('A' AS BLOB))
          AND 25 * length(CAST('A' AS BLOB))
      AND "ErrorMessage" COLLATE BINARY IN (
          'DEPENDENCY_UNAVAILABLE', 'DEPENDENCY_TIMEOUT', 'CONCURRENCY_CONFLICT',
          'PERSISTENCE_FAILED', 'WRITE_UNCONFIRMED', 'MAIL_REJECTED',
          'MAIL_FAILED', 'DISPATCH_UNCERTAIN', 'REPORT_REISSUE_REQUIRED',
          'DELIVERY_OBSOLETE', 'RESULT_INCOMPLETE', 'PAYLOAD_INVALID',
          'REPORT_UNBOUND', 'RESULT_UNBOUND', 'HANDLER_UNAVAILABLE',
          'LEASE_EXHAUSTED', 'JOB_FAILED', 'JOB_CANCELLED',
          'JOB_SUPERSEDED', 'LEGACY_REVIEW', 'VERIFICATION_FAILED',
          'EXPORT_FAILED', 'EXPORT_LIMIT', 'PRIVACY_PROCESSING_FAILED',
          'PRIVACY_REVIEW_REQUIRED', 'RETENTION_FAILED', 'QUESTIONS_UNAVAILABLE',
          'SCORING_UNAVAILABLE', 'CLEANUP_FAILED'
      )
  );
-- END REPAIR
*/
