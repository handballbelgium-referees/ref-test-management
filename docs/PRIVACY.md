# Privacy & Data-Subject Requests

This document describes the privacy controls implemented by RefTest Management and the operational procedure for handling requests from test participants. It supports, but does not replace, legal advice or the controller's GDPR compliance obligations.

## Controller and Contact

Open `/privacy` on the deployed application to check the current controller, address,
privacy contact, notice version and effective date. Use `/privacy#privacy-assistance`
for current contact details, including when a participant sends an old notice link.
If these details are unavailable, ask the exam organizer for the approved private
contact channel. Staff should follow the [outage procedure](#staff-assisted-requests-correction-erasure-and-export-support).

## Which notice applies

The shared publication archive supplies the notice in English, Dutch, French and
German. All four translations, the confirmation wording and the public details
take effect together at midnight in `Europe/Brussels` on the approved date.
The public version identifies the edition. The language identifies the wording
that was offered. The [publication procedure](CONFIGURATION.md#publishing-a-privacy-notice)
requires review of each translation and the controller details that will remain
public in the archive.

1. **Before starting.** The welcome screen shows the version, effective date,
   language and link beside an unchecked box. The participant can read the notice
   in another tab without checking the box. A link with `revision` and `lang`
   keeps that edition and language. Older editions are marked as superseded.
   Choosing another translation there leaves the original exam choice alone.
2. **If the offer changes.** Review the new offer and check the box again.
   A language change on welcome also clears the choice. If an old tab cannot
   confirm, reload the application and reopen the valid invitation. If a response
   was lost, check the attempt status first. Resume a running exam with its
   original timer. Never reset an exam just to recover the notice screen.
3. **If the notice cannot be verified.** A new start must wait. Report a missing
   or inconsistent edition to the operator using the
   [cutover and recovery guide](DEPLOYMENT.md#privacy-notice-cutover).
   Keep progress, extensions, submission and access to released results available
   for existing attempts. The export and withdrawal request paths remain available.

### Evidence of a participant choice

The same rules apply to standalone exams and session entries. An affirmative choice
records the edition, language, purpose and server time against the attempt. Only the
confirmation used to start that cycle is bound to its start time. Repeating an
unchanged confirmation after a lost response can return the same evidence.
A successful soft reset, hard reset or revival requires a fresh choice, even with
the same link and edition. Earlier start records remain separate.

Running and completed exams need no new choice. If the original start has matching
evidence in the archive and a newer edition is now current, the participant can
explicitly acknowledge it through the API. That adds a separate record without
changing the original choice, timer or result access.
There is no second prompt. Opening a page, switching languages and resuming cannot
create this acknowledgement.

For exams predating the archive, use only the version and time actually recorded.
Treat missing wording and language as unknown. Do not assign a modern translation
to a historical record. Pending exams require a new confirmation after upgrade.
If a participant disputes a choice or the history cannot be attributed, route it
privately to the owner or deputy under the
[#933 request procedure](GDPR/GDPR-DSAR-PROCEDURE.md). Record the original time
and scope in the restricted register. Keep evidence and links out of support tickets.

## Data Processing

### Data Categories

The service processes participant name, email address, invitation token, assessment progress, answers, score, preferred language, and timestamps. It also holds limited administrator identity and audit data needed to operate and secure the service.
When the [group library](#reusable-participant-groups) is in use, people without
an assessment can also have stored contact details, memberships, confirmation
and expiry times, revisions and a derived mailbox lookup value.

### Purposes and Legal Bases

| Activity               | Purpose                                            | Legal basis          |
| ---------------------- | -------------------------------------------------- | -------------------- |
| Invitation and contact | Send and manage an assessment invitation           | Legitimate interests |
| Reusable group membership | Prepare future exam rosters | Controller to establish and document before use |
| Optional assessment    | Run, score, and communicate an assessment result   | Explicit consent     |
| Service security       | Prevent misuse and investigate operational changes | Legitimate interests |

The server requires [an affirmative choice](#evidence-of-a-participant-choice)
for the current notice before the first start. The record establishes which
wording was offered and when a choice was recorded. It cannot establish that
the participant read or understood the text. The controller must assess the
applicable legal basis and approve the evidence retention policy.

### Recipients

Beyond the service providers above, participant data is disclosed to people inside Handball Belgium as part of running an assessment. Art. 13(1)(e) requires these recipient categories to be named:

- **Assessment administrators.** Staff who create, schedule, and manage assessments see the participant's name, email address, scheduled time, status, and score in the application, and receive batch report emails summarising assessment results.
- **Group managers and authorized organizers.** [Separate grants](SECURITY.md#participant-groups)
  let them maintain shared contacts or select them for a new exam. Group access
  alone reveals no assessment results.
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
| `.AspNetCore.Cookies` | Protected staff authentication ticket | Management API (`RefTestManagement.Api/Identity/SecurityStartup.cs`) | `HttpOnly`, `Secure`, `SameSite=Strict` | 14-day sliding ticket expiry, cleared on successful local sign-out |
| `__Host-RTM-StaffBinding` | Pairs the ticket with the current interactive sign-in so a delayed renewal cannot restore a previous sign-in | Management API (`RefTestManagement.Api/Identity/StaffSession.cs`) | Host-only, path `/`, `HttpOnly`, `Secure`, `SameSite=Strict` | Browser session, replaced at interactive sign-in and cleared on successful local sign-out |
| `.AspNetCore.Correlation.*` | OIDC sign-in correlation | Management API (OIDC handler) | ASP.NET Core defaults | Short-lived; sign-in only |
| `.AspNetCore.OpenIdConnect.Nonce.*` | OIDC nonce replay protection | Management API (OIDC handler) | ASP.NET Core defaults | Short-lived; sign-in only |

These cookies serve necessary authentication and security purposes. The app has no
optional-cookie setting. The identity provider may set its own cookies on its domain.
The policy text requires legal review before publication.

The browser stores the language preference (`app-language`) and cookie banner
acknowledgement in `localStorage`. The exam notice choice and start receipt stay
in memory. Keep the [staff session](SECURITY.md#staff-browser-sessions) comparison
marker and private drafts in application memory only. Tabs exchange a fixed request to
recheck access. Never copy an identity, marker, contact, record ID or draft into that
message, recovery URLs, saved browser state, telemetry or support evidence.

During an outage the app hides private work until the same sign-in and required access
are verified. Signing out or changing accounts discards local staff work, including
contact selections and unsubmitted authorizations. This does not erase saved records
or cancel an accepted operation. If sign-out cannot be confirmed, keep the browser
private until sign-out is verified. Protect ongoing participant exams and public privacy
requests when recovering staff access.

## Retention and Erasure

The configured retention period defaults to three years and accepts only 1–3 years; invalid values stop application startup. The application records both completion and expiry timestamps. A daily `PrivacyRetentionService` erases RefTests that have reached a terminal state after the retention period: `Completed` and `Expired` (measured from their completion/expiry timestamp), and `PendingApproval` and `Rejected` (measured from creation, since neither records a completion timestamp). Before erasure, the service rechecks the record's current eligibility inside the erasure transaction, so a rejected RefTest approved after candidate selection is not anonymized. Failures are isolated per record so later candidates still run. It also repairs a bounded page of already-anonymized RefTests that still contain legacy rejection text, using the same erasure path; each successful repair clears its residual data so later runs can advance without a durable cursor.

Erasure is a two-step, irreversible process:

1. **Anonymize.** The RefTest record is kept, but its name, email, and access token are redacted in place (`***`/equivalent placeholders), and its free-text rejection reason is cleared. The same redaction is applied to personal-data fields recorded in its historical audit trail (e.g. the name/email captured when the RefTest was created or last updated); a retained rejection event keeps its type and timestamp but replaces its reason with `***`. Background jobs referencing the RefTest that are still queued or in flight (invitation/result/report emails) are cancelled and their payloads cleared. Related approval-decision job payloads also have their rejection text removed, including completed jobs. Re-running erasure for one already-anonymized RefTest repairs legacy rejection copies idempotently, and the daily retention service repairs a bounded page of already-anonymized records that still have residual rejection text. The record and its (now redacted) audit trail remain visible to staff, so it stays clear *when* and *why* a RefTest was anonymized. Once anonymized, only the delete/erase action remains available for that RefTest — all other operations are disabled. Participant self-service withdrawal queues this step as durable background work and acknowledges it only after the job is committed; it does not claim erasure is complete at request time.
2. **Permanent delete.** The RefTest row itself is removed entirely. Personal data is redacted from its audit trail first, so nothing identifying is left behind; the (now redacted) trail then follows the normal audit-log retention schedule (see `AuditLogConfiguration.RetentionDays`) rather than being force-deleted.

The standard administrative `deleteRefTests` operation and the participant-facing `withdrawConsent` operation both use this same erasure path. `withdrawConsent` performs step 1; `deleteRefTests` performs step 1 followed by step 2, so a staff delete leaves no personal data whether or not the RefTest was already anonymized. An already delivered email cannot be recalled from a participant's inbox.

### Notice evidence after erasure

Withdrawal and the daily retention sweep anonymize the exam in place. They remove
unused confirmations and optional acknowledgements from the evidence records.
For each actual start, the retained record links the edition, language, choice time
and start time to the redacted attempt. Its offer and replay data can no longer be
used. The existing notice version and acceptance time on the exam are retained.
Treat the remaining history as restricted. There is no separate mailbox index or
renewal of exam retention for these records.

Permanently deleting the exam removes its linked evidence. The redacted audit trail
follows its own schedule. The published translations remain available independently
of individual exams. Review the impact of public historical contact information
before approving an edition.

### Reusable participant groups

Authorized staff may maintain independent copies of a first name, last name and email address
in named groups. Use organizational labels only. Do not enter contact details in group names.
Staff must confirm authority for reusable storage whenever they add, correct or renew a contact.
That confirmation never accepts an exam notice on a participant's behalf. Participants have no
account. An issued exam keeps its own copy and follows its existing erasure and retention rules.

Before enabling this library, the controller must document the specific purpose and lawful
basis, who needs access, contact sources, recipients, processors and retention justification.
Staff confirmation records an operational decision. It cannot supply a missing lawful basis.
Deliver the applicable privacy information when collecting directly. For indirectly sourced
contacts, check [GDPR Articles 13 and 14](https://eur-lex.europa.eu/eli/reg/2016/679/oj/eng/).
Where Article 14 applies, provide the information within a reasonable time, at most one
month, and by first communication or first disclosure if earlier. Record delivery or the
applicable exception outside the group. Waiting for a future exam can miss this deadline.
The library sends no notices automatically. Review the published version and effective date
before entering real contacts. Keep the switches off if these steps are incomplete.

Each membership expires at the UTC confirmation instant plus 12 calendar months. An explicit
renewal or a confirmed correction restarts that period. Renaming, viewing or selecting a group
never does. An expired contact is unavailable to staff immediately. The daily retention sweep
deletes due rows in bounded pages, checking each revision again and retrying failed rows on the
next sweep. Removing a member or retiring a group deletes the affected copies immediately.
Retirement also clears the group name. Group audit changes retain action categories,
revision and counts under the normal actor and timestamp controls. They omit group
names, contact details, member IDs and mailbox lookup values. The audit log cannot
reconstruct a deleted contact or demonstrate that someone received a notice.

For an unambiguous mailbox, verified withdrawal removes matching memberships across groups,
including any awaiting the daily sweep. Known sharing, conflicting records or a dispute
require [private review](#shared-mailbox-review), even if only one membership remains.
The invitation-token flow, exam deletion and ordinary exam retention stay specific
to that exam. These privacy operations
and the daily sweep continue even if group management and selection are both disabled. A stale
draft cannot restore a membership. Re-entry requires a fresh authorized action.
There is no permanent suppression list. Follow the [rollout checklist](DEPLOYMENT.md#participant-group-rollout)
before accepting contacts under a revised notice or expanding the scope of existing challenges.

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
- **Application diagnostics.** The API and Worker report fixed events with limited details
  such as retry counts and HTTP status codes. The application's browser error reporter
  writes only fixed codes to the local console. The upgrade replaces previous free text in
  `Jobs.ErrorMessage` with approved codes while preserving job state, receipts and audit evidence.
  Payloads can still contain personal data. [Issue #944](https://github.com/handballbelgium-referees/ref-test-management/issues/944)
  covers reducing the data they retain.

Earlier logs, hosting access logs, independent collectors and backups may retain personal data.
Review access, retention and any holds with the controller. Follow the
[operator guide](OPERATIONAL-DIAGNOSTICS.md) to check an isolated restore even when its
migration history is current. A clean diagnostic count alone cannot establish that the database
is safe to reconnect. [Restore safeguards (#948)](https://github.com/handballbelgium-referees/ref-test-management/issues/948)
also depend on reconciling prior erasures and outstanding work.

Backups, email-provider retention, and third-party logs are outside the application's database cleanup.
This also applies to export PDFs after email delivery: application cleanup cannot recall a message or
remove copies held by Brevo or the recipient's mailbox. The controller must agree retention and
deletion procedures with the relevant providers and document them. Azure-managed PostgreSQL/MySQL
selected by the Terraform environments retain service-managed backups for seven days, so deleted
participant data may remain recoverable until those backups expire. The Azure SQLite file share has
no automated backup in this configuration; the controller remains responsible for any separate
backup/restore process and for preventing restoration from reintroducing erased data.

## Handling Requests

Use `/privacy/export-request` for the self-service copy of current RefTests and
stored group memberships. For corrections, inaccessible self-service requests
and other questions, use the [current controller contact](#controller-and-contact).

### Self-service access and portability export

The person enters their email address. A matching group membership alone is sufficient, including
an expired row awaiting physical deletion. The application trims the address, uses invariant
uppercasing and compares it exactly against retained memberships and non-anonymized RefTests.
The public form gives the same acknowledgement in every case. Only an unambiguous match
triggers an email to the stored address. The form requires no login. A single-use key proves
access to the mailbox but cannot establish personal identity.

If sharing is possible or automatic verification fails, contact the
[privacy contact](#staff-assisted-requests-correction-erasure-and-export-support). The application
also checks for ambiguity at confirmation, when assembling the document and just before delivery.
It withholds the entire export on ambiguity. A verified delivery stopped for this reason gets a
follow-up flag and remains open for [private handling](#shared-mailbox-review).
Submitting the public form does not create a staff support ticket.

The PDF shows each matching membership with its first name, last name, email, confirmation and
expiry dates and status. Numbers identify groups only within this document. It omits group names,
other members, group audit history and internal group and membership identifiers. An export
does not extend retention or record acceptance of an exam notice.

Each language section links to `/privacy/export-confirmation?lang=<language>#<key>`, so the confirmation page opens in that section's language. Opening a link only displays the confirmation page: the client removes the key from the address bar/history and sends it to the server only after the participant explicitly selects Confirm. The key is single-use and expires after 24 hours by default; its lifetime can be configured from 1 through 168 hours (see [PrivacyChallengeConfiguration](CONFIGURATION.md#privacychallengeconfiguration)).

After confirmation, the application builds the export from the data available at delivery time, not from a snapshot taken when the request was submitted. It includes every then-current, non-anonymized RefTest matched to that email, regardless of RefTest status, and retained audit events attributable to the verified address, including staff actions. Ownership is determined by replaying each stream's creation and email-update events in sequence order. When an email change transfers a RefTest to a new address, the new owner receives that transition with the former owner's identity values redacted, but not events from prior owners; case-and-whitespace-only email changes do not change ownership. Events whose ownership cannot be determined from the retained history are omitted. Archived or previously redacted events are included in their retained form when attributable. Before export, staff/third-party actor identities and known third-party fields are omitted, other email addresses are redacted, and sensitive values such as invitation tokens are removed. Records anonymized before delivery are not included.

The export is sent to the verified address as PDF email attachment(s); each PDF contains a section in every enabled language, following the layout used by RefTest report PDFs. Larger exports may be split into numbered PDF parts, with every part containing all enabled languages. If a part exceeds the email provider's size limit, delivery fails rather than sending a truncated or partial export. Acceptance by the email provider does not prove that the recipient received or opened the message.

Challenge and delivery audits record attempts, verification, attachment counts and safe
failure codes without recipient addresses, raw keys or provider error text. Provider
acceptance clears the protected retry copy of a challenge key. Confirmation clears
challenge state. Successful delivery and terminal failure clear recipient details.
Background cleanup handles expired unverified challenges every 15 minutes by default.
It clears the address, key material and challenge state. The remaining lifecycle
metadata follows the normal retention rules.

If a final delivery attempt loses its worker lease, cleanup checks for a hold before
clearing recipient data. A verified interruption remains available for private review.
If acceptance is unknown, reconcile the [follow-up flag](SECURITY.md#export-follow-up)
privately before taking further action. Never assume a lost response means delivery failed.

Erasure of a matching RefTest or membership cancels outstanding export work for that
address, even if other records remain. It does not settle a held obligation. Challenge
and delivery workers recheck eligibility and recipient details immediately before
handoff. Changed records, revisions or expiry invalidate a prepared PDF. A permitted
retry builds a fresh document. No database lock spans the call to the provider.
Changes after the final check can still race with delivery. The application cannot
recall an accepted message or its attachments.

For [notice evidence](#evidence-of-a-participant-choice), the protected PDF can
include the version, language, purpose, recorded time and associated start time,
including earlier starts when attributable. The delivery check matches evidence
to retained audit events for the verified recipient. An uncertain match is withheld
and flagged for [private follow-up](#staff-assisted-requests-correction-erasure-and-export-support).
Never infer the language or reconstruct a receipt. Existing result restrictions
and [shared mailbox review](#shared-mailbox-review) still apply.

### Self-service email-verified withdrawal of consent

In addition to the invitation-token flow below, the public self-service form linked from `/privacy`
is available at `/privacy/withdrawal-request`. It uses the GraphQL mutations
`requestPrivacyWithdrawal` and `confirmPrivacyWithdrawal` for mailbox-verified withdrawal without
an account or invitation token. The request operation wraps the email address in its `input`
object, and the confirmation operation wraps the one-time key in its `input` object. The request
trims and case-insensitively matches the address against non-anonymized RefTests, retained
group memberships and unexpired failed roster entries, including entries in a retry cooldown. It returns the same
`privacyWithdrawalRequestAcknowledgement.acknowledged: true` response whether or not anything
matches. Only an unambiguous match can trigger a one-time verification email. The response never
includes RefTest records or participant details.
When only failed entries match, the validated address from the request is used solely for the
temporary challenge. Challenge audits separately count matching RefTests, failed entries and memberships.
Challenge and batch audit data omit the recipient address and raw one-time key.

Matching uses a nullable indexed 32-byte SHA-256 key of the UTF-8 form produced by the canonical
`Trim().ToUpperInvariant()` email normalizer. Treat this key as pseudonymous personal data.
The application updates it with every RefTest email change and clears it during erasure.
Before indexed withdrawal matching, the API backfills missing keys on non-anonymized
RefTests in bounded batches with optimistic concurrency checks. If backfill fails, automatic
withdrawal cannot proceed. For RefTests and stored memberships the application checks the full
normalized email after the digest lookup. Matching names are used only to detect
possible sharing among contacts at that exact address. Failed entries have only
the lookup digest for mailbox matching and cannot establish identity. Control
of the mailbox must still be verified.

Before rollout or reopening after a restore, follow the
[shared mailbox cutover](DEPLOYMENT.md#shared-mailbox-verification-cutover).
Stop old writers and consumers, run the application migration and reconcile historical
concerns with the restricted register before resuming automation. A scan of current data
cannot reconstruct earlier sharing once evidence disappears. Keep unresolved legacy
withdrawals on the private path, even if a batch contains only one exam. Use the
application normalizer throughout. Keep private intake open if readiness checks fail.

Each enabled-language section of the verification email links to
`/privacy/withdrawal-confirmation?lang=<language>#<key>`. Opening the link only renders a
confirmation prompt: the client immediately removes the fragment from the visible address bar and
browser history, preserves the language query, and sends the key to the server only after the
participant explicitly selects Confirm. Email scanners and prefetchers therefore do not confirm
the request. The UI makes no participant lookup and does not reveal whether the submitted address
matched a record.

The server accepts an unexpired, unused key only once. In one serializable transaction it checks
all three populations again. If ambiguity appears during confirmation, it consumes the
valid key and preserves the interruption for private handling without erasing records.
Otherwise it erases matching memberships, withdraws live failed entries, clears any expired checks
and queues work only for actual RefTests. If a retry already created a RefTest, that attempt
falls under the normal withdrawal process. Confirmation without matching exams needs no batch or job.
The transaction commits before the server returns
`privacyWithdrawalConfirmationResult.accepted: true`. If no matching records remain, the key is
durably consumed without new work. The acknowledgement alone cannot prove that
anonymization finished. The worker checks authority and
mailbox evidence again for each exam before erasure. New ambiguity stops further
mailbox-based erasure and preserves completed outcomes. Held work stays open without
consuming retries. Invalid, expired, reused, and rate-limited attempts
are not accepted. Request and confirmation attempts are separately rate-limited per client address
(default five requests and ten confirmations per 60 seconds); the shared settings are documented in
[Security](SECURITY.md#public-consent-withdrawal-verification) and
[PrivacyChallengeConfiguration](CONFIGURATION.md#privacychallengeconfiguration).

### Self-service invitation-token withdrawal (any status, including completed)

An invitation or session credential covers only its own RefTest. It leaves other
attempts, group memberships and failed entries at the same mailbox intact. A valid
direct withdrawal may proceed for that exam during private review. It can take over
that exam's held withdrawal without releasing the rest of the batch.

On the welcome, in-progress or results page, the participant explicitly confirms
withdrawal. The server verifies the credential and commits the withdrawal target
and worker job together. The acknowledgement confirms queueing. Check the actual
outcome separately. A job that disappears or ends before processing can be replaced
when work is due. Active leases and retry delays prevent duplicate processing.
After five failed attempts, escalate the exhausted target through job monitoring.
Distinguish exhausted and privately handled targets from successful automatic erasure.

The worker publishes the anonymization update after committing the erasure. Even
for a completed exam, staff can still see the completion time, score and fact that
the exam took place, with the participant's name and email redacted. Permanent
deletion requires a separate request through the standard erasure process.

### Shared mailbox review

Confirmed sharing, conflicting contact records or a privately reported dispute stop
automatic mailbox exports and withdrawals. This protection applies even when optional
features are off. Repeat exams for the same name alone do not trigger it. Equal names,
one remaining contact or control of a mailbox cannot settle an existing concern.
A single uncontested failed roster entry still permits verified withdrawal. Retry
material never appears in an export.

**Refer the request privately** to the designated privacy owner or authorized
deputy. Agree a safe return channel and verify only the requester's scope. Keep evidence,
disposition and original deadlines in the restricted register. Report possible sharing
even if both people have identical names. Check work already sent or completed separately.
The public form does not open a support case. Never treat an invalid link as verified work.

**The owner or deputy** uses the explicit `privacy:review-mailbox` grant and the
[mailbox review procedure](GDPR/GDPR-DSAR-PROCEDURE.md#review-a-shared-or-disputed-mailbox).
Review one exact address and one interruption at a time. Never use a matching timestamp
alone to decide which request was handled. Resolve a verified person's request privately
while sharing continues. End review only when the concern itself is resolved. Earlier
verification links and interrupted work never restart. A fresh request needs a new check.

The application keeps a pseudonymous address lookup, random identifier, reason category,
review dates and revision. Treat the lookup as personal data. Private evidence stays
outside the application. Schedule review **12 calendar months** from the UTC creation
time or the last documented decision to retain the requirement. Viewing, reuse, a new
signal, a public request and membership renewal never extend that period. Overdue review
keeps automation blocked. The application removes the lookup when affected records and
pending work are both gone. A daily sweep rechecks remaining requirements and reports
aggregate counts. Escalate failures and overdue work privately. Keep the case evidence
schedule, request deadlines and the separate exam, membership and retry periods intact.

### Staff-assisted requests (correction, erasure, and export support)

Follow the [privacy request procedure](GDPR/GDPR-DSAR-PROCEDURE.md) for all assisted cases.
Forward the request privately to the designated privacy owner or authorized deputy. Preserve
the original receipt time and requested scope, even during an outage. Use the approved
restricted register or its temporary fallback. Keep only the necessary private reference
for contacting the requester. Never put case details or access instructions in Git or GitHub.

A shared address can involve several people. The self-service response deliberately
does not identify a match or open a support ticket. Direct anyone sharing an address,
or unable to complete verification, to the controller contact on the privacy notice.
Record and triage requests promptly. Do not send information about another person to
that address. Agree a private return channel, verify identity proportionately and
select only the requester's records across all affected groups and exams. A matching
name and address can still belong to different people. Check known sharing, name
changes, reused mailboxes and requests made by representatives individually.
Document the decision and follow up on related records without copying unrelated contacts.
See the [EDPB guidance on identification and authentication](https://www.edpb.europa.eu/system/files/documents/2023-04/edpb_guidelines_202201_data_subject_rights_access_v2_en.pdf#page=24).

1. **Verify before acting.** Use a proportionate check before disclosing, changing or erasing
   data. Recheck the intended recipient and any new ambiguity before handoff. Verify a
   representative's authority separately. Escalate uncertainty through the private route.
2. **Locate the relevant records.** Use the appropriate `ref-tests` permissions for exams.
   Someone with only a reusable contact needs no exam identifier. Work with an authorized
   [group manager](PARTICIPANT-GROUPS.md#maintain-the-library) to check each relevant group.
   There is no global member search. Check failed roster entries separately where applicable.
3. **Support access.** If the request goes beyond self-service, arrange a secure response
   limited to the verified person's data. Check delivery and refer omitted or withheld
   material for a decision. A pending result stays protected. For an updated self-service
   copy after publication, the participant makes a new request and confirms a fresh challenge.
4. **Correct only the necessary fields.** Follow the [standalone exam process](#correcting-a-standalone-exam-address)
   for an individual invitation. Each group correction requires renewed authority
   for storage and starts a fresh retention period. A linked exam participant's name and
   email are fixed even before the first start. Refer linked identity corrections to the
   controller. Never substitute another participant.
5. **Check erasure by scope.** Remove each verified membership separately when authorized.
   Leave other people's entries intact. Handle exam erasure separately. A permitted staff
   delete anonymizes and removes the RefTest in one action, retaining a redacted audit trail.
   A confirmed invitation withdrawal covers one exam only. Verify each queued outcome.
   Escalate exhausted retries and keep unfinished work open even if the batch is terminal.
6. **Follow through.** Assign processor referrals and any required recipient notifications
   separately. Check each outcome and escalate delays. Follow the procedure's
   [response deadlines](GDPR/GDPR-DSAR-PROCEDURE.md#response-deadlines) for replies,
   extensions and refusals. Record the response and resolve outstanding tasks before closure.

**When a control is off**, keep the request assigned and the original deadline in force.
[Feature toggles](FEATURE-TOGGLES.md) restrict staff actions. They cannot grant permission.
Record unavailable checks privately and escalate them to the controller and the responsible
operator. Never bypass a denial or assume a hidden screen means there are no records.

- Group management and import are independent. If management is off, the picker cannot
  serve as a search or correction tool. If import is off, authorized maintenance can still
  proceed when enabled. With both off, withdrawal, expiry and privacy duties continue.
- Disabling discretionary staff deletion leaves protected privacy processing in place.
  Where no permitted route covers the request, escalate the outstanding scope.
- Disabling audit browsing leaves recording and redaction active. A
  [follow-up flag](SECURITY.md#export-follow-up) can precede failed delivery. It supplies
  neither an assigned case nor proof of delivery. Report any inability to detect or reconcile
  exceptions through the private escalation route.
- Optional invitation, result and report mail controls and staff attachment formats do not
  control privacy challenges, privacy mail or the privacy PDF. A provider outage can still
  prevent delivery. Keep uncertain outcomes open.

### Correcting a standalone exam address

1. **Verify the person and destination privately.** A matching name, a shared mailbox
   or possession of the old link alone cannot establish identity. If unsure, stop
   and use the [privacy request procedure](GDPR/GDPR-DSAR-PROCEDURE.md). Refer linked
   exams, previous starts, resets and gaps in the history to the privacy owner.
   [#949](https://github.com/handballbelgium-referees/ref-test-management/issues/949)
   is future work for linked and historical corrections. Never substitute a participant.
2. **Check eligibility.** An editor with live `ref-tests:update-details` can correct
   a never-started standalone exam in `Pending`, `PendingApproval`, `Rejected` or
   `Expired`. In **Edit Participant**, confirm it is the same person. A name-only
   edit or equivalent address leaves access intact. The change applies to this
   exam only. Check reusable contacts and other exams separately.
3. **Review the invitation choice.** Saving a different address invalidates the old
   link and browser sessions because anyone holding them could otherwise see the
   corrected details. The participant must accept the current notice again before
   starting. Correction removes unused confirmations for the old address across
   all editions. The historical audit trail and exam dates remain intact. Only an eligible
   pending exam can queue mail now. An [existing invitation](FEATURE-TOGGLES.md#correcting-an-invitation-address)
   may still go to the corrected address even if the replacement box is unchecked.
4. **Check the outcome.** A committed correction retires unverified export and
   withdrawal challenges for both addresses. Anyone still needing one can make a
   fresh request. Previously displayed details and mail in transit cannot be recalled.
   If a message may have reached the wrong person, escalate privately at once.
   Ask anyone using an obsolete link to open their latest invitation or contact
   the organizer. Never disclose the corrected address to the old link holder.

**Private review required** means the edit saved nothing and the old link may
still work. An unresolved verified withdrawal for this exam or an outstanding
verified export for either mailbox blocks the change, even after retries stop.
Immediately refer the access risk and any outstanding obligations to the privacy
owner or deputy under the [restricted procedure](GDPR/GDPR-DSAR-PROCEDURE.md).
Keep the original deadlines. Never redirect, cancel or mark an owed response
complete to permit an edit. After authorized resolution, reopen the current
record and verify eligibility again.

## Release Checklist

Before releasing a privacy-related change, confirm:

- the [published edition](CONFIGURATION.md#publishing-a-privacy-notice) agrees with the controller-approved text, contact details, effective date and actual processing, including Worker retention
- the database migrations are applied
- all hosts return the same approved notice in all four supported languages and any [restored archive](DEPLOYMENT.md#privacy-notice-cutover) matches the private publication record
- the owner and deputy have verified the restricted register, private escalation channel and outage fallback using the [operations checklist](GDPR/GDPR-OPERATIONS-EVIDENCE.md)
- before enabling groups, prior-scope challenges have completed or expired, pending verified exports are resolved and a private staff-verification channel is available
- the invitation email includes a link to the public privacy notice
- processor agreements and international-transfer safeguards are current
- the controller's records of processing activities and legitimate-interests assessment are current
- operators have verified active log destinations, access and retention, including downstream exports, using synthetic checks and private evidence
- backup and restore procedures do not reintroduce erased participant data without a documented follow-up deletion process

## Limitations

The application does not itself determine the controller's legal basis, execute processor agreements, assess international transfers, or submit supervisory-authority notifications. Those are controller responsibilities and should be reviewed with qualified privacy counsel.

## Operational compliance records

This repository provides the [privacy request procedure](GDPR/GDPR-DSAR-PROCEDURE.md)
and an [operations checklist](GDPR/GDPR-OPERATIONS-EVIDENCE.md). The controller keeps the
actual register, access instructions and operational evidence outside source control.
Request the private instructions from the privacy owner or authorized deputy.

The controller also maintains private records for processor agreements, backup and logging
controls, processing activities (RoPA) and legal basis.
