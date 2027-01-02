# Operational diagnostics and job recovery

Use this guide when a request fails, a delivery stalls or a restored database is waiting for clearance.
**Check the current state before acting.** A failure can occur after a provider accepts mail or after a
database commits. A code alone never authorizes a retry, an unlock, a correction or release of a hold.

## First response

1. An existing authorized operator checks the affected time window, host role, event family, operation
   and outcome. Count affected operations and compare first failure, recovery and current backlog.
   Keep the investigation inside restricted tools. Share only aggregate counts and pass or fail results.
2. Check authoritative state using the existing restricted access path. For a job, check status,
   disposition, owner, lease expiry, attempts, due time, current settings and delivery evidence.
   For an exam, check current authorization, recipient binding, timing, consent and publication stage.
   Do not display job bodies, old failure text, raw request data or provider responses for routine triage.
3. If delivery may have occurred, stop manual resends. Preserve reservations, acceptance records,
   intents and any verified privacy obligation. Pause the affected optional dispatch category when
   appropriate. For unresolved privacy work, follow the [#933 request procedure](GDPR/GDPR-DSAR-PROCEDURE.md)
   and involve the privacy owner or deputy. Do not use a mailbox correction as a delivery probe.
4. Escalate suspected disclosure immediately using the private incident process. Restrict the affected
   collector and preserve required evidence under the controller's instructions. Keep real identifiers,
   diagnostic references, log excerpts and case information out of Git, tickets and shared workspaces.

## Reading an event

The API (including combined mode) and Worker use the same output rules before settings load and
during outages. Application records use UTC, host, severity, a fixed event and an optional known source.
Errors and critical records go to stderr. Lower enabled levels go to stdout. Log levels control volume.
No feature switch, Debug setting or staff permission allows verbose exception output. A disabled or
broken sink can leave no signal. Check current state independently.

For a numbered event, read `category`, `code`, `operation`, `outcome` and `ref`. The process creates
the opaque reference for a request, pass or attempt. Use it only within the restricted log viewer to
group related events. Do not expect the same value after a restart or on a later attempt. The queue key
and provider idempotency key stay separate. Optional facts include a known job kind, attempt and limit,
HTTP status, aggregate count and duration in milliseconds. Use bounded labels for monitoring. Never
index individual references as metric labels.

The job column `Jobs.ErrorMessage` stores a subset of the codes below or null. Completion clears it.
Null alone conveys no delivery decision. Existing aggregate events such as `JOBS_FOUND`,
`JOB_COMPLETED`, `LIMITER_FAILURE` and `LIMITER_RECOVERED` help confirm progress. A service refusal
and the worker's saved outcome can describe one attempt. Count the worker outcome once.

### Code reference

| Event and category | Code | Meaning and operator check |
|---|---|---|
| 93801 runtime | `STARTUP_FAILED` | Host initialization stopped. Verify the deployment and readiness dependencies. |
| 93801 runtime | `CONFIG_INVALID` | Configuration was refused. Check the approved configuration privately. |
| 93801 runtime | `DEPENDENCY_UNAVAILABLE` | A required service is unavailable. Check health and recovery. |
| 93801 runtime | `DEPENDENCY_TIMEOUT` | A dependency exceeded its deadline. Check whether work completed remotely. |
| 93801 runtime | `UNEXPECTED` | No approved classification applies. Reproduce with synthetic inputs. |
| 93802 request | `REQUEST_FAILED` | The request could not finish. Check its current state before another action. |
| 93802 request | `VALIDATION_REFUSED` | Input was refused. Follow the normal validation guidance. |
| 93802 request | `CONCURRENCY_CONFLICT` | Another write competed. Reload and verify the winning version. |
| 93802 request | `PERSISTENCE_FAILED` | A database operation failed. Verify availability, schema and commit state. |
| 93802 request | `WRITE_UNCONFIRMED` | A save could not be confirmed. Verify the transaction and any external handoff. |
| 93803 access | `IDENTITY_UNAVAILABLE` | Identity verification or refresh failed. Check provider health. |
| 93803 access | `PERMISSION_CHECK_FAILED` | Access could not be verified. Preserve the refusal and check permission refresh. |
| 93803 access | `SESSION_UNAVAILABLE` | Session coordination failed. Check Redis, ownership and lease expiry. |
| 93803 access | `SUBSCRIPTION_FAILED` | A refresh or subscription failed. Reload authoritative state without repeating the mutation. |
| 93804 delivery | `MAIL_REJECTED` | The provider confirmed refusal. Check the saved outcome and remaining budget. |
| 93804 delivery | `MAIL_FAILED` | Mail processing failed. Verify acceptance independently. |
| 93804 delivery | `DISPATCH_UNCERTAIN` | Acceptance may have occurred. Reconcile before any retry. |
| 93804 delivery | `REPORT_REISSUE_REQUIRED` | An old report cannot resume. Review a new request and its permitted formats. |
| 93804 delivery | `DELIVERY_OBSOLETE` | The old delivery is no longer applicable. Verify current eligibility. |
| 93804 delivery | `RESULT_INCOMPLETE` | Required result data is incomplete. Check grading and publication evidence. |
| 93805 jobs | `PAYLOAD_INVALID` | The handler cannot process the stored input. Compare producer and consumer versions. |
| 93805 jobs | `REPORT_UNBOUND` | A legacy report lacks a verifiable binding. Keep it quarantined. |
| 93805 jobs | `RESULT_UNBOUND` | A result lacks the required binding. Keep it quarantined. |
| 93805 jobs | `HANDLER_UNAVAILABLE` | A job handler is unavailable. Verify worker registrations and build compatibility. |
| 93805 jobs | `LEASE_EXHAUSTED` | The last permitted lease expired. Check outstanding obligations and receipts. |
| 93805 jobs | `JOB_FAILED` | Ordinary job failure. Check the saved state and retry budget. |
| 93805 jobs | `JOB_CANCELLED` | Work was cancelled. Confirm intended terminal state. |
| 93805 jobs | `JOB_SUPERSEDED` | A replacement or competing transition took precedence. Use the winner. |
| 93805 jobs | `LEGACY_REVIEW` | Earlier evidence cannot establish a specific cause. Review before acting. |
| 93806 privacy | `VERIFICATION_FAILED` | Verification processing failed. Check validity and remaining work privately. |
| 93806 privacy | `EXPORT_FAILED` | Export preparation or delivery failed. Check verified obligations. |
| 93806 privacy | `EXPORT_LIMIT` | Export size exceeded the limit. Arrange private follow-up. |
| 93806 privacy | `PRIVACY_PROCESSING_FAILED` | Privacy processing failed. Check affected batch progress and exhausted targets. |
| 93806 privacy | `PRIVACY_REVIEW_REQUIRED` | Automated handling is blocked. Use the restricted verification procedure. |
| 93806 privacy | `RETENTION_FAILED` | A retention action failed. Check pending work, exceptions and last successful pass. |
| 93807 integrations | `LOGO_UNAVAILABLE` | Required branding could not be obtained. Check the asset service. |
| 93807 integrations | `QUESTIONS_UNAVAILABLE` | The question service could not provide the requested information. Check connectivity and health. |
| 93807 integrations | `SCORING_UNAVAILABLE` | Scoring is unavailable. Preserve stored rules and verify grading state. |
| 93807 integrations | `CLEANUP_FAILED` | Maintenance failed. Check the next pass and remaining backlog. |
| Browser | `CLIENT_BOOTSTRAP` | The application could not start. Check the deployed assets and startup dependencies. |
| Browser | `CLIENT_UNHANDLED` | The client caught an unexpected failure. Reproduce without participant data. |
| Browser | `CLIENT_OPERATION` | A reportable public operation failed after its permitted attempts. |
| Browser | `CLIENT_STREAM` | A reportable stream failed or a detail event was unrecognized. Refresh the authorized view. |

The browser reporter emits a single fixed argument per signal. Private GraphQL operations bypass the
transport reporter. Browser network tools, extensions, proxies and third-party collectors may
independently observe traffic. Do not request a real browser trace to investigate these codes.

## Mail startup failures

For `CONFIG_INVALID`, use the host role and operation to narrow a private configuration review.
The event omits the rejected value. Inspect the sources and compare the effective values against
the [deployment approvals](CONFIGURATION.md#emailtrust) privately.

| Operation | Check |
| --- | --- |
| `MailApplicationOrigin` | Missing, malformed or overridden application approval |
| `MailLogoOrigin` | Invalid or overridden optional logo approval |
| `MailBaseUrl` | Public origin and exact port against the application approval |
| `MailLogoBaseUrl` | Asset override against either approved origin |
| `MailBrevoApiUrl` | Official HTTPS base and exact path |
| `MailTrust` | Unexpected keys, invalid section shape or conflicting registrations |

Correct the deployment, restart and [verify each role](DEPLOYMENT.md#trusted-mail-destinations).
A 3xx after handoff is an unsuccessful send with unknown acceptance. Never follow the redirect
or record its target. Preserve receipts and reconcile invitations, staged results, approvals,
reports and export PDFs before any further send. A verification challenge retains its bounded
queue retry policy. Keep response bodies and headers out of logs and case notes.

## Worked examples

These are synthetic scenarios.

- **Retry.** An invitation gets HTTP 429 and the worker records `RetryPending`, attempt 1 of 3.
  The receipt permits another attempt. Leave the existing job in place. If dispatch pauses, preserve
  its due time and budget. On resumption verify current eligibility and one acceptance. Never increment
  attempts, unlock a lease or enqueue a replacement by hand.
- **Quarantine.** After a version change an unbound report is cancelled. Count affected jobs,
  verify version compatibility and keep the cancellation. If a replacement is needed, staff review
  recipients, publication and permitted formats before requesting a fresh report.
- **Ambiguous dispatch.** The worker disappears while a result intent is in flight. Its final lease
  expires and the intent enters reconciliation. Verify reservations, intent and provider acceptance
  privately. Do not resend on failed status, a timeout or a missing completion signal. Preserve any
  unresolved export or withdrawal for private follow-up.
- **Interrupted cleanup.** A maintenance process stops after the diagnostic update. Keep writers
  drained. Verify transaction state and migration history. If the migration is absent, rerun the
  supported migration. If recorded, use the restore check below. Verify unchanged business counts.
- **Restored database.** A restored copy has current history and five jobs. The count check finds
  three invalid diagnostics. After authorization, repair the isolated copy and repeat the check.
  Expect zero invalid values, five jobs and unchanged null and canonical values. Keep delivery blocked
  until the separate restoration checks pass.

For uncertain creation, first look up the committed state. Only use an existing replay contract, such
as the original session creation request ID. Never automatically repeat standalone creation.
A deferred job stays deferred. A superseded worker has no authority over the winning state.

## Release and restore procedure

### 1. Authorize the window

- Identify the rollout owner, rollback owner and access reviewers. Confirm the controller's retention
  schedule, any evidence holds, a protected backup and an isolated restore rehearsal. Legacy prose is
  irreversibly removed. Stop if authority, a hold decision, capacity or a maintenance window is missing.
- Inventory stdout, stderr, forwarding rules, platform access logs, APM and trace agents, database
  diagnostics, alerts, support exports, crash dumps, archives and backups. Verify destinations, read
  grants, expiry and deletion procedures. Protect historical copies under existing retention rules.
  Application cleanup does not purge these systems. Never change a schedule unilaterally.
- Rehearse on an isolated copy using only synthetic failures. Include plain markers, addresses, URLs,
  credential-shaped input, nested exceptions and provider bodies. Confirm positive safe fields and
  absence of markers in the application, downstream views, samples, alerts and exports. Verify recovery
  and storage impact at the planned volume. Unknown active collectors or failed checks block cutover.
  Keep operator roles, decisions, counts, review dates and pass or fail in the restricted release record.

### 2. Drain and migrate

1. Follow the [deployment procedure](DEPLOYMENT.md) for all earlier prerequisites. Account for current
   exams, delayed work and in-flight reservations. Stop producers, workers and automatic restarts,
   including combined hosts. A feature pause leaves other writers active.
2. Capture aggregate job counts by status and disposition, null count, versions and protected checks
   of payload, binding, timing, receipt, intent, notice, audit and pending privacy facts. Do not select
   the old text. Confirm the correct provider, target and migration lineage.
3. From the matching released Worker directory with approved deployment settings, run the migration
   once while other writers are stopped.

   ```text
   dotnet RefTestManagement.Worker.dll --migrate
   ```

   The four provider projects each supply `NormalizeJobDiagnostics` after `AddPrivacyNoticeEditions`.
   Every non-null value is replaced, even one that looks like a valid code. Reconciliation, report
   reissue, obsolescence and cancellation use the structured disposition, kind and status. Everything
   else gets the legacy review code. The operation changes only the diagnostic column. Down cannot
   recreate prose. A combined host also migrates on boot. Admit only one controlled instance first.
4. Verify exit status, recorded migration, stable counts and business facts, and zero invalid values
   with the matching query below. Check earlier upgrade obligations independently, including mailbox
   reconciliation. Admit only compatible instances. Check safe startup output, first polls, feature
   pause and resume, privacy cleanup, authorization and synthetic requests before restoring traffic.

### 3. Count and repair on an isolated restore

Keep all outbound delivery and writers off. Check supported migration history on the copy, even
if the backup is recent. Run the entire file for the selected database. Each returns one aggregate
`InvalidCount` and leaves the repair commented out.

| Provider | Count and separately authorized repair |
|---|---|
| SQLite | [SQLite.sql](operations/job-diagnostics/SQLite.sql) |
| SQL Server | [SqlServer.sql](operations/job-diagnostics/SqlServer.sql) |
| PostgreSQL | [PostgreSQL.sql](operations/job-diagnostics/PostgreSQL.sql) |
| MySQL | [MySQL.sql](operations/job-diagnostics/MySQL.sql) |

- If the migration is absent, follow the normal isolated upgrade path in step 2. Never edit migration history.
- If the migration is recorded and the count is positive, stop and obtain specific repair authorization.
  Run **only** the statement between `-- BEGIN REPAIR` and `-- END REPAIR` on the isolated copy.
  It preserves nulls and already canonical codes. Compare the affected count and repeat the read-only
  query. Stop on any residual or unexpected change. A second repair should find no eligible rows.
- A zero count proves only that non-null values match the catalog. It cannot establish the provenance
  of an already valid string. Reconcile privacy actions, retention clocks, settings and locks, active
  notice edition, publication, pending deliveries and provider evidence. Require explicit recovery
  approval before reconnecting. Never infer permission to send from an old job state.

### 4. Stop or roll back

On disclosure, duplicate action, unreconciled evidence or weakened access controls, halt affected
writers and collectors. Keep required evidence protected. Prefer a forward fix or a preverified
compatible package that preserves the diagnostic boundary. Never redeploy a free-text writer,
regenerate lost text or restore an unsafe database for diagnosis. Any required restore restarts
in isolation at step 3. Record the decision and remaining external risks privately.

## Related work

[Job payload minimization #944](https://github.com/handballbelgium-referees/ref-test-management/issues/944)
must preserve the evidence needed for export cleanup, recipient correction, notification handoff and
result reconciliation. The diagnostic column is independent of payload retention.
[Restore controls #948](https://github.com/handballbelgium-referees/ref-test-management/issues/948)
must repeat the count and isolation checks even when migration history is current. Future staff
guidance, live updates and configuration must keep operator references private and use current
authorized facts for actions. See [security](SECURITY.md), [configuration](CONFIGURATION.md)
and [feature controls](FEATURE-TOGGLES.md).
