-- MySQL | RTM-938 v1. A verified copy has zero invalid diagnostics.
-- Binary strings preserve case and trailing bytes regardless of the connection collation.
-- Run the whole file to count. For a separately authorized repair on an isolated
-- restore with writers stopped and the migration recorded, run only the statement
-- between the markers. Repeat the count before considering reconnection.
SELECT COUNT(*) AS `InvalidCount`
FROM `Jobs`
WHERE `ErrorMessage` IS NOT NULL
  AND NOT (
      OCTET_LENGTH(`ErrorMessage`) BETWEEN 10 AND 25
      AND CAST(`ErrorMessage` AS BINARY) IN (
          _binary'DEPENDENCY_UNAVAILABLE', _binary'DEPENDENCY_TIMEOUT', _binary'CONCURRENCY_CONFLICT',
          _binary'PERSISTENCE_FAILED', _binary'WRITE_UNCONFIRMED', _binary'MAIL_REJECTED',
          _binary'MAIL_FAILED', _binary'DISPATCH_UNCERTAIN', _binary'REPORT_REISSUE_REQUIRED',
          _binary'DELIVERY_OBSOLETE', _binary'RESULT_INCOMPLETE', _binary'PAYLOAD_INVALID',
          _binary'REPORT_UNBOUND', _binary'RESULT_UNBOUND', _binary'HANDLER_UNAVAILABLE',
          _binary'LEASE_EXHAUSTED', _binary'JOB_FAILED', _binary'JOB_CANCELLED',
          _binary'JOB_SUPERSEDED', _binary'LEGACY_REVIEW', _binary'VERIFICATION_FAILED',
          _binary'EXPORT_FAILED', _binary'EXPORT_LIMIT', _binary'PRIVACY_PROCESSING_FAILED',
          _binary'PRIVACY_REVIEW_REQUIRED', _binary'RETENTION_FAILED', _binary'QUESTIONS_UNAVAILABLE',
          _binary'SCORING_UNAVAILABLE', _binary'CLEANUP_FAILED'
      )
  );

/*
-- BEGIN REPAIR
UPDATE `Jobs`
SET `ErrorMessage` = CASE
    WHEN CAST(`Disposition` AS BINARY) = _binary'ReconciliationRequired' THEN 'DISPATCH_UNCERTAIN'
    WHEN CAST(`Disposition` AS BINARY) = _binary'ReissueRequired'
         AND CAST(`JobType` AS BINARY) = _binary'ReportEmail' THEN 'REPORT_REISSUE_REQUIRED'
    WHEN CAST(`Disposition` AS BINARY) = _binary'Obsolete' THEN 'DELIVERY_OBSOLETE'
    WHEN CAST(`Status` AS BINARY) = _binary'Cancelled' THEN 'JOB_CANCELLED'
    ELSE 'LEGACY_REVIEW'
END
WHERE `ErrorMessage` IS NOT NULL
  AND NOT (
      OCTET_LENGTH(`ErrorMessage`) BETWEEN 10 AND 25
      AND CAST(`ErrorMessage` AS BINARY) IN (
          _binary'DEPENDENCY_UNAVAILABLE', _binary'DEPENDENCY_TIMEOUT', _binary'CONCURRENCY_CONFLICT',
          _binary'PERSISTENCE_FAILED', _binary'WRITE_UNCONFIRMED', _binary'MAIL_REJECTED',
          _binary'MAIL_FAILED', _binary'DISPATCH_UNCERTAIN', _binary'REPORT_REISSUE_REQUIRED',
          _binary'DELIVERY_OBSOLETE', _binary'RESULT_INCOMPLETE', _binary'PAYLOAD_INVALID',
          _binary'REPORT_UNBOUND', _binary'RESULT_UNBOUND', _binary'HANDLER_UNAVAILABLE',
          _binary'LEASE_EXHAUSTED', _binary'JOB_FAILED', _binary'JOB_CANCELLED',
          _binary'JOB_SUPERSEDED', _binary'LEGACY_REVIEW', _binary'VERIFICATION_FAILED',
          _binary'EXPORT_FAILED', _binary'EXPORT_LIMIT', _binary'PRIVACY_PROCESSING_FAILED',
          _binary'PRIVACY_REVIEW_REQUIRED', _binary'RETENTION_FAILED', _binary'QUESTIONS_UNAVAILABLE',
          _binary'SCORING_UNAVAILABLE', _binary'CLEANUP_FAILED'
      )
  );
-- END REPAIR
*/
