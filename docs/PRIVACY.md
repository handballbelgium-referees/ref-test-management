# Privacy & Data-Subject Requests

This document describes the privacy controls implemented by RefTest Management and the operational procedure for handling requests from test participants. It supports, but does not replace, legal advice or the controller's GDPR compliance obligations.

## Controller and Contact

| Item                   | Value                                      |
| ---------------------- | ------------------------------------------ |
| Data controller        | Kristof Gilis                              |
| Correspondence address | Pipelstraat 26, 3800 Sint-Truiden, Belgium |
| Privacy contact        | kristof.gilis@outlook.be                   |
| Current notice version | `1.0`, effective 3 August 2026             |

The public privacy notice is available at `/privacy` in English, Dutch, French, and German.

## Data Processing

### Data Categories

The service processes participant name, email address, invitation token, assessment progress, answers, score, preferred language, and timestamps. It also holds limited administrator identity and audit data needed to operate and secure the service.

### Purposes and Legal Bases

| Activity               | Purpose                                            | Legal basis          |
| ---------------------- | -------------------------------------------------- | -------------------- |
| Invitation and contact | Send and manage an assessment invitation           | Legitimate interests |
| Optional assessment    | Run, score, and communicate an assessment result   | Explicit consent     |
| Service security       | Prevent misuse and investigate operational changes | Legitimate interests |

The application requires an affirmative acceptance of the current privacy-notice version before a participant can start an assessment. The server persists the accepted version and timestamp, and rejects attempts to start without it. Because the controller must be able to demonstrate that consent was given (Art. 7(1)), the accepted version and timestamp are retained when a record is anonymized — on their own, detached from the redacted name and email, they no longer identify anyone.

### Recipients

Beyond the service providers above, participant data is disclosed to people inside Handball Belgium as part of running an assessment. Art. 13(1)(e) requires these recipient categories to be named:

- **Assessment administrators.** Staff who create, schedule, and manage assessments see the participant's name, email address, scheduled time, status, and score in the application, and receive batch report emails summarising assessment results.
- **Approvers and creators.** When an assessment requires approval, designated approvers
  receive the request and the assessment creator receives the decision. Both messages use
  the name, email address, opening and start deadline of each participant still eligible
  for that notification at dispatch.

No participant data is disclosed to any other recipient, and none is sold or used for marketing.

### Service Providers

The notice identifies the following service providers:

- **Brevo**: email delivery. Brevo's DPA is entered into by the organization on subscription and applies to all accounts; it is listed under My Profile > Legal Documents in the Brevo account and is Appendix 3 of Brevo's Terms of Use. Brevo's sub-processors include US-based providers, so transfers rely on the Standard Contractual Clauses and the EU-US Data Privacy Framework (Annex 2 of the Terms).
- **Auth0 / Keycloak**: authentication. Auth0 is the current identity provider. The application plans to move to Keycloak; this notice will be updated when that switch takes effect, including the new provider's data-processing terms.
- **IHF Rules Questions**: operated by the controller; not a third-party service provider.

Before production use, the controller must confirm each third-party provider's data-processing agreement, hosting location, and any required safeguards for international transfers.

### Cookies

The public cookie policy lives on its own page (`/cookies`), with a summary and link in the privacy notice (`/privacy#cookies`). A footer link and a notice-only cookie banner point to `/cookies`. The banner stores its acknowledgement in `localStorage` under `cookie-notice-acknowledged`; it is not a cookie.

| Cookie | Purpose | Set by | Attributes | Lifetime |
|---|---|---|---|---|
| `.AspNetCore.Cookies` | Authentication session | Management API (`RefTestManagement.Api/Identity/SecurityStartup.cs`) | `HttpOnly`, `Secure`, `SameSite=Strict` | ASP.NET Core defaults (14-day sliding expiry); removed on sign-out |
| `.AspNetCore.Correlation.*` | OIDC sign-in correlation | Management API (OIDC handler) | ASP.NET Core defaults | Short-lived; sign-in only |
| `.AspNetCore.OpenIdConnect.Nonce.*` | OIDC nonce replay protection | Management API (OIDC handler) | ASP.NET Core defaults | Short-lived; sign-in only |

Strictly necessary cookies do not require consent under GDPR/ePrivacy, so there is no optional-cookie setting. The language preference (`app-language`) is stored in `localStorage`, not a cookie. Auth0 may set its own cookies on its domain during login. The policy text requires legal review before publication.

## Retention and Erasure

The configured retention period defaults to three years and accepts only 1–3 years; invalid values stop application startup. The application records both completion and expiry timestamps. A daily `PrivacyRetentionService` erases RefTests that have reached a terminal state after the retention period: `Completed` and `Expired` (measured from their completion/expiry timestamp), and `PendingApproval` and `Rejected` (measured from creation, since neither records a completion timestamp). Before erasure, the service rechecks the record's current eligibility inside the erasure transaction, so a rejected RefTest approved after candidate selection is not anonymized. Failures are isolated per record so later candidates still run. It also repairs a bounded page of already-anonymized RefTests that still contain legacy rejection text, using the same erasure path; each successful repair clears its residual data so later runs can advance without a durable cursor.

Erasure is a two-step, irreversible process:

1. **Anonymize.** The RefTest record is kept, but its name, email, and access token are redacted in place (`***`/equivalent placeholders), and its free-text rejection reason is cleared. The same redaction is applied to personal-data fields recorded in its historical audit trail (e.g. the name/email captured when the RefTest was created or last updated); a retained rejection event keeps its type and timestamp but replaces its reason with `***`. Background jobs referencing the RefTest that are still queued or in flight (invitation/result/report emails) are cancelled and their payloads cleared. Related approval-decision job payloads also have their rejection text removed, including completed jobs. Re-running erasure for one already-anonymized RefTest repairs legacy rejection copies idempotently, and the daily retention service repairs a bounded page of already-anonymized records that still have residual rejection text. The record and its (now redacted) audit trail remain visible to staff, so it stays clear *when* and *why* a RefTest was anonymized. Once anonymized, only the delete/erase action remains available for that RefTest — all other operations are disabled. Participant self-service withdrawal queues this step as durable background work and acknowledges it only after the job is committed; it does not claim erasure is complete at request time.
2. **Permanent delete.** The RefTest row itself is removed entirely. Personal data is redacted from its audit trail first, so nothing identifying is left behind; the (now redacted) trail then follows the normal audit-log retention schedule (see `AuditLogConfiguration.RetentionDays`) rather than being force-deleted.

The standard administrative `deleteRefTests` operation and the participant-facing `withdrawConsent` operation both use this same erasure path. `withdrawConsent` performs step 1; `deleteRefTests` performs step 1 followed by step 2, so a staff delete leaves no personal data whether or not the RefTest was already anonymized. An already delivered email cannot be recalled from a participant's inbox.

### Exam schedules and invitations

The opening, start deadline, time zone and invitation timing belong to the assessment.
The [individual invitation](SECURITY.md#the-participant-invitation-token) shows the
participant their current window before consent without exposing the roster or questions.
Opening the link does not start the exam. A change of dates preserves that link. An old
email can still show the previous dates, so notify each affected participant privately
and direct them to their original link. Never send a roster or a group of invitation links.

New invitation jobs store an attempt ID, a credential hash, a schedule revision when
available and the automatic or manual send intent. They omit the recipient's name, address
and usable link. Older jobs may still contain recipient fields. The worker reads the current
details and protected credential from the attempt and rechecks eligibility before dispatch.
Treat the queue and identifiers as sensitive. Inspect aggregate counts during
[rollout](DEPLOYMENT.md#exam-scheduling-rollout) and keep payloads out of diagnostics.

The personal-data export shows the effective opening and start deadline with their zone and
offsets at preparation time. The audit trail records schedule changes, including previous and
new dates and the staff actor. The existing export redaction and audit retention rules apply.
Once an invitation has been accepted by the provider, changing dates or withdrawing consent
cannot recall it.

### Exam sessions and failed roster entries

A successful roster entry refers to its RefTest. The RefTest holds the participant's identity
and individual invitation data. Keep names and contact details out of session labels.
The first committed start permanently closes the roster to additions. A reset, erasure or
deletion cannot reopen it.

If creation fails, there is no RefTest or participant credential for that entry. For **seven days
from the original submission**, the application keeps two pseudonymous values on the entry.
One is a time-limited, protected digest of the original participant details and roster identifiers.
It lets staff retry the same place by re-entering those details, including after a restart.
The other is the normalized email lookup digest used for mailbox withdrawal. Both are personal
data. Neither stores a readable name or address. Repeated mismatches trigger a per-entry cooldown.
An unavailable protection key prevents a retry and does not prevent withdrawal.
The first mismatch blocks another attempt for five seconds. The delay doubles up to five
minutes and stops at the original retry deadline. A closed exam window blocks recovery
without counting a mismatch. Rescheduling cannot extend the seven-day retention period.

A retry cannot extend the deadline or replace a participant. Success or verified withdrawal
clears both values, the deadline, the rejection count and the cooldown. At expiry the application
rejects retries and stops issuing challenges for that entry immediately. The withdrawal cleanup
worker clears expired values and throttle state in pages of up to 500 entries per cycle, oldest
deadline first. Physical removal can lag expiry if the worker is down or has a backlog.
The [cleanup interval](CONFIGURATION.md#privacychallengeconfiguration) defaults to 15 minutes.
Changing it or the lifetime of an emailed verification key leaves the seven-day deadline unchanged.

The staff workflow keeps review details in memory and requests session data without writing
to the shared client cache. After reopening the page, organizers use the original submission
time and row number to find a failed entry and supply the details again. The saved receipt
contains opaque row and entry identifiers and outcomes. It cannot restore the submitted
names or email addresses. Treat the organizer's source list as personal data as well.

For a linked RefTest, the erasure transaction also updates its roster entry. A committed
participant withdrawal is recorded separately from routine anonymization. Staff deletion leaves
a removed entry unless a prior withdrawal already applies. The remaining entry preserves the
roster position and prevents replay from recreating an attempt. Membership audit events carry
identifiers and action or failure codes. They omit participant details and retry material.
The [session totals](../README.md#reading-the-totals) count withdrawn and otherwise
anonymized entries as excluded. A withdrawal of a failed entry moves it out of the
uncreated count without creating a test. Staff deletion after withdrawal preserves
that withdrawal count. Only staff with [result access](SECURITY.md#reftests) see the
separate withdrawal and anonymization totals.

### Known limits of erasure

These are bounded, deliberate limits rather than gaps, and are disclosed here so the picture is complete:

- **A provider handoff already in progress may still deliver.** Privacy challenge and export handlers recheck persisted state immediately before provider submission; if erasure committed before that check, the provider call is skipped. Erasure concurrent with or after the final check can still race with submission because no database lock is held across network I/O. A provider-accepted message cannot be recalled.
- **Completed jobs keep other payload data briefly.** Erasure removes rejection text from related approval-decision payloads, including completed jobs, but leaves their remaining payload (which may include names, email, and score) for normal cleanup — 7 days for completed jobs, 30 for failed ones.
- **Audit events lose personal data on the audit retention schedule, not on request.** Erasing or deleting a specific RefTest redacts *that* RefTest's audit trail immediately. For other events, the daily audit cleanup redacts the payload and actor identity once the event passes `AuditLogConfiguration.RetentionDays` (90 days by default), keeping only what happened and when. It also repairs residual rejection reasons on aged `RefTestRejected` events in bounded batches, even if `RedactedAt` was already stamped or the related RefTest was deleted; it changes the event payload without resetting existing archive or redaction metadata.
- **Application logs.** Logs no longer record participant names, email addresses, invitation tokens, test URLs, or scores; records are identified by their RefTest id, and recipient addresses are masked. Logs written before this change may still contain personal data and are subject to the hosting provider's own retention, not the application's.

Backups, email-provider retention, and third-party logs are outside the application's database cleanup.
This also applies to export PDFs after email delivery: application cleanup cannot recall a message or
remove copies held by Brevo or the recipient's mailbox. The controller must agree retention and
deletion procedures with the relevant providers and document them. Azure-managed PostgreSQL/MySQL
selected by the Terraform environments retain service-managed backups for seven days, so deleted
participant data may remain recoverable until those backups expire. The Azure SQLite file share has
no automated backup in this configuration; the controller remains responsible for any separate
backup/restore process and for preventing restoration from reintroducing erased data.

## Handling Requests

Access and portability requests for current RefTest records can be made through the public self-service export request form at `/privacy/export-request`, linked from the privacy notice at `/privacy`. Other requests, including corrections and requests that cannot be completed through the self-service flow, can be sent to `kristof.gilis@outlook.be`.

### Self-service access and portability export

The participant enters the email address used for their RefTest. The application trims the address and matches it case-insensitively against RefTest records that have not been anonymized. The form returns the same acknowledgement whether or not a record matches; only a matching address is queued for a verification email with a section for every enabled language. The public GraphQL operations require no login or Auth0 permission. Control of the matching mailbox, demonstrated with a one-time key, is the confirmation method; it is not an independent legal-identity check.

Each language section links to `/privacy/export-confirmation?lang=<language>#<key>`, so the confirmation page opens in that section's language. Opening a link only displays the confirmation page: the client removes the key from the address bar/history and sends it to the server only after the participant explicitly selects Confirm. The key is single-use and expires after 24 hours by default; its lifetime can be configured from 1 through 168 hours (see [PrivacyChallengeConfiguration](CONFIGURATION.md#privacychallengeconfiguration)).

After confirmation, the application builds the export from the data available at delivery time, not from a snapshot taken when the request was submitted. It includes every then-current, non-anonymized RefTest matched to that email, regardless of RefTest status, and retained audit events attributable to the verified address, including staff actions. Ownership is determined by replaying each stream's creation and email-update events in sequence order. When an email change transfers a RefTest to a new address, the new owner receives that transition with the former owner's identity values redacted, but not events from prior owners; case-and-whitespace-only email changes do not change ownership. Events whose ownership cannot be determined from the retained history are omitted. Archived or previously redacted events are included in their retained form when attributable. Before export, staff/third-party actor identities and known third-party fields are omitted, other email addresses are redacted, and sensitive values such as invitation tokens are removed. Records anonymized before delivery are not included.

The export is sent to the verified address as PDF email attachment(s); each PDF contains a section in every enabled language, following the layout used by RefTest report PDFs. Larger exports may be split into numbered PDF parts, with every part containing all enabled languages. If a part exceeds the email provider's size limit, delivery fails rather than sending a truncated or partial export. Acceptance by the email provider does not prove that the recipient received or opened the message.

Challenge and delivery events are recorded on a separate audit stream with non-sensitive lifecycle details such as attempts, verification, attachment count, and safe failure codes. These events do not contain the recipient address, raw key, or provider error text and follow the normal audit-log retention and cleanup policy. Challenge-email handlers recheck that the persisted challenge remains valid immediately before provider submission. Once the provider accepts the challenge email, its protected retry copy of the key is cleared. Confirmation clears the challenge state; successful delivery or terminal failure also clears the request's recipient details. If a final-attempt export job loses its worker lease or otherwise becomes terminal without clearing its request, the job is failed and background cleanup clears the request's recipient details. When provider acceptance cannot be determined, the audit records an unknown outcome rather than claiming the message was not accepted. An expired, unverified request is cleaned up by a background service every 15 minutes by default: it clears the email, key hash, protected key, and challenge state. The request row remains as non-identifying lifecycle metadata; this cleanup does not change global audit retention.

If any RefTest for the matching email is erased before an export is complete, the application clears all uncleared export requests for that address and cancels their pending or in-flight challenge and delivery jobs, even if other RefTests for the same address remain. After preparing the email payload, challenge and delivery workers recheck immediately before provider handoff that the request/challenge is still valid and its persisted recipient and protected key still match. This prevents handoff when erasure has completed before the final check, but an erasure concurrent with or after that check can still race with handoff; no database transaction or row lock is held across network I/O. Once an email has been accepted by the provider, the application cannot recall it or its PDF attachments.

### Self-service email-verified withdrawal of consent

In addition to the invitation-token flow below, the public self-service form linked from `/privacy`
is available at `/privacy/withdrawal-request`. It uses the GraphQL mutations
`requestPrivacyWithdrawal` and `confirmPrivacyWithdrawal` for mailbox-verified withdrawal without
an account or invitation token. The request operation wraps the email address in its `input`
object, and the confirmation operation wraps the one-time key in its `input` object. The request
trims and case-insensitively matches the address against non-anonymized RefTests and
unexpired failed roster entries, including entries in a retry cooldown. It returns the same
`privacyWithdrawalRequestAcknowledgement.acknowledged: true` response whether or not anything
matches. Only a matching address is queued for a one-time verification email. The response never
includes RefTest records or participant details.
When only failed entries match, the validated address from the request is used solely for the
temporary challenge. Challenge audits count matching RefTests and failed entries separately.
Challenge and batch audit data omit the recipient address and raw one-time key.

Matching uses a nullable indexed 32-byte SHA-256 key of the UTF-8 form produced by the canonical
`Trim().ToUpperInvariant()` email normalizer. The key is derived/pseudonymous personal data, not
anonymization or confidentiality; it is maintained with every RefTest email change and cleared
during erasure. The schema migration only adds the column and index: the API backfills existing
non-anonymized rows in bounded batches using the same application helper and optimistic concurrency
token before each indexed lookup. The lookup does not proceed until no eligible row has a missing
key. For RefTests the application also checks the full normalized email after the digest lookup.
Failed entries have only the lookup digest. Control of the mailbox must still be verified.

For rollout, stop old application instances and other writers that do not maintain this key before
applying the provider migration and deploying the new application. Keep account-free withdrawal
traffic paused until the new version is active; its first valid request or confirmation performs
the idempotent batch backfill before matching. If backfill cannot complete, matching/challenge
creation is not attempted and confirmation is not accepted. Do not bypass the application backfill
with provider-specific SQL normalization or enable a legacy application writer after backfill; if a
legacy writer cannot be drained, keep the flow disabled until it is.

Each enabled-language section of the verification email links to
`/privacy/withdrawal-confirmation?lang=<language>#<key>`. Opening the link only renders a
confirmation prompt: the client immediately removes the fragment from the visible address bar and
browser history, preserves the language query, and sends the key to the server only after the
participant explicitly selects Confirm. Email scanners and prefetchers therefore do not confirm
the request. The UI makes no participant lookup and does not reveal whether the submitted address
matched a record.

The server accepts an unexpired, unused key only once. In one serializable transaction it checks
both sets of matches again, withdraws live failed entries immediately, clears any expired checks
and queues work only for actual RefTests. If a retry already created a RefTest, that attempt
falls under the normal withdrawal process. A failure-only confirmation needs no batch or job.
The transaction commits before the server returns
`privacyWithdrawalConfirmationResult.accepted: true`. If no matching records remain, the key is
durably consumed without new work. That acknowledgement means processing is queued when there is
work to do, not that anonymization is complete. Invalid, expired, reused, and rate-limited attempts
are not accepted. Request and confirmation attempts are separately rate-limited per client address
(default five requests and ten confirmations per 60 seconds); the shared settings are documented in
[Security](SECURITY.md#public-consent-withdrawal-verification) and
[PrivacyChallengeConfiguration](CONFIGURATION.md#privacychallengeconfiguration).

### Self-service invitation-token withdrawal (any status, including completed)

An invitation or session credential covers only its own RefTest. It does not withdraw other
attempts or failed entries associated with the same mailbox.

A participant can request withdrawal of consent using only their invitation link, via the explicitly confirmed "withdraw consent" action on the welcome, in-progress, and results pages. The server verifies the invitation-token hash and atomically commits a one-RefTest withdrawal target and its durable worker job; no second email or mailbox check is involved. The page then acknowledges that processing is queued, not that anonymization has finished. an unfinished target suppresses duplicate work while a batch job is processable or its retry is waiting for backoff. If a job is missing or terminal and a target is due, either participant request flow or scheduled privacy cleanup reconciles the same batch and commits at most one replacement job; active leases and completed batches are left alone. Target failures use durable increasing backoff and stop after five attempts, with only a sanitized failure category retained for operational follow-up. Once every target is complete or exhausted, the batch is terminal; an exhausted target also fails the batch job through the existing job-queue failure/monitoring path. Completed target IDs are removed after that terminal failure is durable. The worker uses the same erasure path as bulk withdrawal and publishes the anonymization update only after the erasure transaction commits. The action is available regardless of RefTest status, including `Completed`, because anonymizing no longer destroys the record or its audit trail outright — the completion timestamp, score, and the fact that the RefTest happened remain visible to staff (with the name/email redacted); only a subsequent, separate request permanently deletes the row. A participant or controller may request permanent deletion of an already-anonymized RefTest at any time via the standard erasure process; since it no longer holds personal data, no further identity verification is needed for that step.

### Staff-assisted requests (correction, erasure, and export support)

1. Record the request date, requester contact details, requested right, and RefTest identifier if available.
2. For requests handled by staff, verify the requester's identity using a proportionate method before disclosing, correcting, or erasing data. Do not ask for more personal data than necessary.
3. Locate the RefTest using the authorized administration interface; access to participant details requires the relevant `ref-tests` permission.
4. If the participant cannot use self-service or asks for information outside its scope, prepare a secure copy of the relevant data and send it only after identity verification.
5. For corrections, update the minimum necessary fields through the administration interface. A linked exam participant's name and email are fixed even before the first start. Refer corrections for linked identities to the controller instead of substituting a participant.
6. For erasure or withdrawal of consent (any status, if the participant no longer has their token or prefers not to use self-service), delete the RefTest using the administration interface. A staff delete anonymizes the record and removes the row in a single action, leaving a redacted audit trail behind as proof that the erasure happened.
7. Reply without undue delay and normally within one month. Record the action taken and any lawful reason for a refusal or extension.
8. Where a processor received relevant data, follow the processor's documented deletion or request-handling process.

## Release Checklist

Before releasing a privacy-related change, confirm:

- the published controller contact details and notice version are correct in `PrivacyConfiguration`
- the database migrations are applied
- the privacy notice is complete in all four supported languages
- the invitation email includes a link to the public privacy notice
- processor agreements and international-transfer safeguards are current
- the controller's records of processing activities and legitimate-interests assessment are current
- backup and restore procedures do not reintroduce erased participant data without a documented follow-up deletion process

## Limitations

The application does not itself determine the controller's legal basis, execute processor agreements, assess international transfers, or submit supervisory-authority notifications. Those are controller responsibilities and should be reviewed with qualified privacy counsel.

## Operational compliance records

Controller-owned operational evidence sits outside application source code and is not kept in
this repository. The controller maintains these records in its own document system:

- GDPR processor and DPA register
- GDPR operations evidence (backups, logging, DSAR)
- GDPR record of processing activities (RoPA)
- GDPR legal-basis record
- GDPR DSAR operating procedure
