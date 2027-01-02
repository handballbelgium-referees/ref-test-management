-- SqlServer | RTM-938 v1. A verified copy has zero invalid diagnostics.
-- BIN2 checks case and code units. Exact nvarchar byte lengths also reject SQL padding.
-- Run the whole file to count. For a separately authorized repair on an isolated
-- restore with writers stopped and the migration recorded, run only the statement
-- between the markers. Repeat the count before considering reconnection.
SELECT COUNT_BIG(*) AS [InvalidCount]
FROM [Jobs]
WHERE [ErrorMessage] IS NOT NULL
  AND NOT (
      (DATALENGTH([ErrorMessage]) = 20 AND [ErrorMessage] COLLATE Latin1_General_100_BIN2
         = N'JOB_FAILED')
      OR (DATALENGTH([ErrorMessage]) = 22 AND [ErrorMessage] COLLATE Latin1_General_100_BIN2
         = N'MAIL_FAILED')
      OR (DATALENGTH([ErrorMessage]) = 24 AND [ErrorMessage] COLLATE Latin1_General_100_BIN2
         = N'EXPORT_LIMIT')
      OR (DATALENGTH([ErrorMessage]) = 26 AND [ErrorMessage] COLLATE Latin1_General_100_BIN2
         IN (N'MAIL_REJECTED', N'JOB_CANCELLED', N'LEGACY_REVIEW', N'EXPORT_FAILED'))
      OR (DATALENGTH([ErrorMessage]) = 28 AND [ErrorMessage] COLLATE Latin1_General_100_BIN2
         IN (N'REPORT_UNBOUND', N'RESULT_UNBOUND', N'JOB_SUPERSEDED', N'CLEANUP_FAILED'))
      OR (DATALENGTH([ErrorMessage]) = 30 AND [ErrorMessage] COLLATE Latin1_General_100_BIN2
         IN (N'PAYLOAD_INVALID', N'LEASE_EXHAUSTED'))
      OR (DATALENGTH([ErrorMessage]) = 32 AND [ErrorMessage] COLLATE Latin1_General_100_BIN2
         = N'RETENTION_FAILED')
      OR (DATALENGTH([ErrorMessage]) = 34 AND [ErrorMessage] COLLATE Latin1_General_100_BIN2
         IN (N'WRITE_UNCONFIRMED', N'DELIVERY_OBSOLETE', N'RESULT_INCOMPLETE'))
      OR (DATALENGTH([ErrorMessage]) = 36 AND [ErrorMessage] COLLATE Latin1_General_100_BIN2
         IN (N'DEPENDENCY_TIMEOUT', N'PERSISTENCE_FAILED', N'DISPATCH_UNCERTAIN'))
      OR (DATALENGTH([ErrorMessage]) = 38 AND [ErrorMessage] COLLATE Latin1_General_100_BIN2
         IN (N'HANDLER_UNAVAILABLE', N'VERIFICATION_FAILED', N'SCORING_UNAVAILABLE'))
      OR (DATALENGTH([ErrorMessage]) = 40 AND [ErrorMessage] COLLATE Latin1_General_100_BIN2
         = N'CONCURRENCY_CONFLICT')
      OR (DATALENGTH([ErrorMessage]) = 42 AND [ErrorMessage] COLLATE Latin1_General_100_BIN2
         = N'QUESTIONS_UNAVAILABLE')
      OR (DATALENGTH([ErrorMessage]) = 44 AND [ErrorMessage] COLLATE Latin1_General_100_BIN2
         = N'DEPENDENCY_UNAVAILABLE')
      OR (DATALENGTH([ErrorMessage]) = 46 AND [ErrorMessage] COLLATE Latin1_General_100_BIN2
         IN (N'REPORT_REISSUE_REQUIRED', N'PRIVACY_REVIEW_REQUIRED'))
      OR (DATALENGTH([ErrorMessage]) = 50 AND [ErrorMessage] COLLATE Latin1_General_100_BIN2
         = N'PRIVACY_PROCESSING_FAILED')
  );

/*
-- BEGIN REPAIR
UPDATE [Jobs]
SET [ErrorMessage] = CASE
    WHEN [Disposition] COLLATE Latin1_General_100_BIN2 = N'ReconciliationRequired'
         AND DATALENGTH([Disposition]) = DATALENGTH(N'ReconciliationRequired') THEN 'DISPATCH_UNCERTAIN'
    WHEN [Disposition] COLLATE Latin1_General_100_BIN2 = N'ReissueRequired'
         AND DATALENGTH([Disposition]) = DATALENGTH(N'ReissueRequired')
         AND [JobType] COLLATE Latin1_General_100_BIN2 = N'ReportEmail'
         AND DATALENGTH([JobType]) = DATALENGTH(N'ReportEmail') THEN 'REPORT_REISSUE_REQUIRED'
    WHEN [Disposition] COLLATE Latin1_General_100_BIN2 = N'Obsolete'
         AND DATALENGTH([Disposition]) = DATALENGTH(N'Obsolete') THEN 'DELIVERY_OBSOLETE'
    WHEN [Status] COLLATE Latin1_General_100_BIN2 = N'Cancelled'
         AND DATALENGTH([Status]) = DATALENGTH(N'Cancelled') THEN 'JOB_CANCELLED'
    ELSE 'LEGACY_REVIEW'
END
WHERE [ErrorMessage] IS NOT NULL
  AND NOT (
      (DATALENGTH([ErrorMessage]) = 20 AND [ErrorMessage] COLLATE Latin1_General_100_BIN2
         = N'JOB_FAILED')
      OR (DATALENGTH([ErrorMessage]) = 22 AND [ErrorMessage] COLLATE Latin1_General_100_BIN2
         = N'MAIL_FAILED')
      OR (DATALENGTH([ErrorMessage]) = 24 AND [ErrorMessage] COLLATE Latin1_General_100_BIN2
         = N'EXPORT_LIMIT')
      OR (DATALENGTH([ErrorMessage]) = 26 AND [ErrorMessage] COLLATE Latin1_General_100_BIN2
         IN (N'MAIL_REJECTED', N'JOB_CANCELLED', N'LEGACY_REVIEW', N'EXPORT_FAILED'))
      OR (DATALENGTH([ErrorMessage]) = 28 AND [ErrorMessage] COLLATE Latin1_General_100_BIN2
         IN (N'REPORT_UNBOUND', N'RESULT_UNBOUND', N'JOB_SUPERSEDED', N'CLEANUP_FAILED'))
      OR (DATALENGTH([ErrorMessage]) = 30 AND [ErrorMessage] COLLATE Latin1_General_100_BIN2
         IN (N'PAYLOAD_INVALID', N'LEASE_EXHAUSTED'))
      OR (DATALENGTH([ErrorMessage]) = 32 AND [ErrorMessage] COLLATE Latin1_General_100_BIN2
         = N'RETENTION_FAILED')
      OR (DATALENGTH([ErrorMessage]) = 34 AND [ErrorMessage] COLLATE Latin1_General_100_BIN2
         IN (N'WRITE_UNCONFIRMED', N'DELIVERY_OBSOLETE', N'RESULT_INCOMPLETE'))
      OR (DATALENGTH([ErrorMessage]) = 36 AND [ErrorMessage] COLLATE Latin1_General_100_BIN2
         IN (N'DEPENDENCY_TIMEOUT', N'PERSISTENCE_FAILED', N'DISPATCH_UNCERTAIN'))
      OR (DATALENGTH([ErrorMessage]) = 38 AND [ErrorMessage] COLLATE Latin1_General_100_BIN2
         IN (N'HANDLER_UNAVAILABLE', N'VERIFICATION_FAILED', N'SCORING_UNAVAILABLE'))
      OR (DATALENGTH([ErrorMessage]) = 40 AND [ErrorMessage] COLLATE Latin1_General_100_BIN2
         = N'CONCURRENCY_CONFLICT')
      OR (DATALENGTH([ErrorMessage]) = 42 AND [ErrorMessage] COLLATE Latin1_General_100_BIN2
         = N'QUESTIONS_UNAVAILABLE')
      OR (DATALENGTH([ErrorMessage]) = 44 AND [ErrorMessage] COLLATE Latin1_General_100_BIN2
         = N'DEPENDENCY_UNAVAILABLE')
      OR (DATALENGTH([ErrorMessage]) = 46 AND [ErrorMessage] COLLATE Latin1_General_100_BIN2
         IN (N'REPORT_REISSUE_REQUIRED', N'PRIVACY_REVIEW_REQUIRED'))
      OR (DATALENGTH([ErrorMessage]) = 50 AND [ErrorMessage] COLLATE Latin1_General_100_BIN2
         = N'PRIVACY_PROCESSING_FAILED')
  );
-- END REPAIR
*/
