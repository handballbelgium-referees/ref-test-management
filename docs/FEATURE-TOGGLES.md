# Feature toggles

In [Application settings](APPLICATION-SETTINGS.md#review-a-change), open **Feature toggles**.
Search for an action and review its dependencies, the effect on issued exams and the impact
on queued work. A switch can restrict what a permission allows. It cannot grant access,
including for administrators. Changes apply across the installation.

For a release, follow [deployment and rollback](DEPLOYMENT.md#feature-toggle-cutover).
For a live change, start with [defaults](#defaults-and-restoration) and
[mail safeguards](#before-pausing-email). The tables list the exact .NET keys.
Use two underscores in place of each colon for environment variables.

## Defaults and restoration

Of the 48 controls below, the original 45 start enabled. [Shared RefTest templates](#shared-reftest-templates)
and both [participant group controls](#participant-groups) start disabled. Omit their deployment keys
to keep these defaults.
A deployment lock wins over a saved choice, which wins over the inherited deployment value.
Use the same inputs on every API and Worker. For example, set `Features__CreateSessions=false`
to change the deployment default. To enforce that default even when an override exists, add
`Features:CreateSessions` to the indexed `ApplicationSettings__LockedKeys` list.
Follow the [deployment examples](APPLICATION-SETTINGS.md#deployment-examples) when changing locks.

Use **Restore inherited value** to remove a saved choice. Check the actual inherited value
before confirming. The next eligible action sees the change. Restoring a switch never
recreates a cancelled job or an action nobody requested. Keep the settings editor and
deployment recovery available even if all optional features are off.

Diagnostic protection has no switch. It applies before settings load and during a
settings outage. Log levels control volume while the allowed fields stay fixed.
Pausing dispatch leaves other writers and privacy work active. Follow the
[operator guide](OPERATIONAL-DIAGNOSTICS.md) to isolate writers for an upgrade or restore.

A configured switch can be unavailable while a prerequisite is off. Its saved choice
survives and becomes effective when the prerequisite returns. Review those indirect
changes before saving. For example, pausing standalone creation also prevents batch
creation. Session creation and additions to existing sessions have separate controls.

## When a change takes effect

The **Check** column tells you where the setting takes effect. **Default** is the
built-in value before deployment configuration and saved overrides.

| Check | Decision |
| --- | --- |
| Creation | Check the submitted options before creating titles, fetching questions or writing records. A staff command admitted before a pause can finish. Confirmed sessions keep their policies and draw. |
| Staff action | Check one current snapshot for the whole command, including nested choices and all targets. A disabled action rejects the batch before writes. Other domain errors retain their existing handling. |
| Browser | Control a local tool. Paste and column choices have no separate server request. A server cannot distinguish pasted values from typed ones. Its destination, lookup, selection and batch checks still apply. |
| Read | Check each query, protected field or staff stream. Recheck streams before delivery and during idle periods. |
| Admission | Decide whether to stage new optional work. Existing requests keep their original commitments. |
| Dispatch | Check eligibility, the current claim and the latest settings before provider handoff to each recipient. An in-flight provider call may finish. |
| Attachment | Confirm the enabled formats when queuing a staff report. Recheck the requested set before rendering and sending. |

Authorization and ownership checks still apply. Every separate mutation gets its own
decision. A session receipt may return a previously authorized outcome after the switch
changes. Retry an interrupted submission using the same operation, request ID and original
rows. Altering the draft cannot amend committed work. A failed-entry retry still needs
the original eligible slot, grants and seven-day window.

| Signal | Staff response |
| --- | --- |
| `FEATURE_DISABLED` | Refresh the available actions and review the draft. The refused action did not run. Avoid retrying unchanged input. |
| `SETTINGS_UNAVAILABLE` | Check the settings store, versions and host reports. Optional commands and dispatch wait for verified state. Keep serving protected operations where their dependencies are healthy. |
| `CREATION_DEFAULTS_STALE` | Review the new defaults and confirm again. |
| `REPORT_FORMATS_STALE` | Inspect the current attachment list and submit a fresh confirmation. |
| Interrupted connection | Check the authoritative result or original receipt before repeating a command. A missing response does not prove a failed send. |

The staff client refreshes capabilities on navigation, permission change, focus,
reconnection, a settings save or a refusal, and every 30 seconds in active use. During a stream pause
the visible list, detail and roster refresh periodically. Server checks apply immediately
even to a tab that still shows a button. A staff stream pause leaves the participant's
timer and session lock connected.

### Staff session isolation

[Staff session checks](SECURITY.md#staff-browser-sessions) are always on. There is no
catalog entry, release switch or operator override. Turning `Features:StaffLiveUpdates`
off or locking it off stops optional staff streams. Session checks on tab return,
the visible-tab check every 60 seconds, verification before writes and private cleanup
continue independently. A capabilities version fallback still requires session binding.

If settings are unavailable, keep affected drafts locked. Restore them only for the same
verified sign-in with current access. Preserve authorized settings recovery. On verified
loss of a grant or feature, discard affected work even if the feature is later restored.
For example, losing `ManageParticipantGroups` closes the contact editor. Evaluate
`ImportParticipantGroups` separately for the destination. Restoring a feature must never
replay a pending write.

### Mandatory mailbox review

`previewMailboxReview` and `applyMailboxReview` require the dedicated
[`privacy:review-mailbox` permission](SECURITY.md#private-mailbox-verification).
There is no switch for private verification, marker retention, withdrawal authority or
the final delivery checks. Disabling group management, group import, audit browsing,
staff live updates or optional mail cannot release a hold or remove these protections.
A settings outage does not grant access. Keep the private intake channel available
when the identity provider cannot verify a reviewer.

The `/mailbox-review` route has no capability dependency. Creation and roster
switches still control new admissions. A pause of `DeleteTests` leaves mandatory
withdrawals active. A pause of `ReportPdf` or `ReportExcel` leaves the private
export verification and publication checks intact. Protect retained records and
recheck held work on every retry, including when restoring an optional capability.
Future settings and live updates (#931 and #930) must preserve this boundary.

### Mandatory privacy notice checks

There is no switch for [notice publication](CONFIGURATION.md#publishing-a-privacy-notice),
public reading, confirmation, the exchange and first-start checks, recovery or
the evidence lifecycle. These controls apply to standalone and session exams
with every optional feature off, locked or unavailable. Staff live updates can
be disconnected. The server still checks the current edition at each decision.
An unavailable edition blocks new starts. Keep authorized resume, extensions,
progress, submission, released results and privacy requests available during
[recovery](DEPLOYMENT.md#privacy-notice-cutover).

Optional controls may prevent a new reset or revival. Once one succeeds,
the next start requires a fresh [participant choice](PRIVACY.md#evidence-of-a-participant-choice).
A mailbox correction revokes outstanding proof even with optional delivery paused.
Templates, group selections and staff authorization for contact storage can never
make that choice. Turning off staff audit browsing does not stop evidence recording.

## Destination checks always apply

All 48 switches leave [mail destination validation](CONFIGURATION.md#emailtrust) in force.
An empty queue, disabled requests, paused dispatch, absent provider key or unavailable settings
store cannot relax startup checks. Existing commitments still require revalidation at dispatch.
The final eligibility check runs after request preparation. Neither the URL nor the credential
can be selected by a switch. Privacy requests remain protected when optional features are off.
During a configuration outage follow the [private request procedure](GDPR/GDPR-DSAR-PROCEDURE.md)
while operators restore service.

## Before pausing email

Review pending, held and processing totals and their observation time. They count
jobs, including planning work. They cannot predict the number of messages or people.
A missing estimate means unknown. Counts may change between review and save.
Identify approaching last-start deadlines and outstanding release obligations first.

- To stop new requests, disable the relevant opt-in, request or notification control.
  Existing work stays queued and remains eligible for dispatch.
- To pause provider handoff, disable dispatch for that category. An email already handed
  to the provider cannot be recalled. Defer discretionary rotation if the replacement
  would be blocked. A [recipient correction](#correcting-an-invitation-address) still
  revokes the old link.
- On resume, only still-valid invitations, results and approval notices may send.
  Review uncertain handoffs before retrying. Never resend a confirmed delivery.
- Staff reports require a fresh selection after a dispatch pause. Outstanding unsent
  reports expire, including the unsent part of a partially delivered batch. To disable both
  PDF and Excel, also stop new report requests in the same reviewed change. A report
  with a removed attachment format requires a fresh request.

| Category | While paused and on resume |
| --- | --- |
| Invitations | Automatic commitments can wait. Explicit invitation sends require active dispatch. Resume only for an approved pending attempt with valid consent, matching token and a current delivery window. The last-start deadline is exclusive. A delivered credential needs safe replacement. Restaging the same intent does not require new admission. |
| Results | Eligible explicit requests can still queue. Keep version 3 planning, saved due times, release evaluation, coalescing and acceptance recovery running. Recheck completion, release stage and disclosure at handoff. A full review can supersede an unsent score. |
| Approval requests | Pending approvals remain actionable. Recheck current entries, directory membership and grants. After the first attempt, a newly discovered approver cannot join that delivery. |
| Decisions | Approving and rejecting still works. Recheck the current decision, creator, entries and erasure state. Drop superseded or unsafe content. |
| Staff reports | Intake also stops. Reconfirm current publication, selected records, recipient policy and formats after resuming. Invalidate any unsent portion of an earlier request, including requests queued before a short pause between worker polls. |

The worker excludes paused categories before filling the ordinary batch. A separate
bounded pass handles due work in paused categories, including expiry and recovery.
Holding releases the claim without spending a delivery attempt or moving the original
due time. While paused, expect the next maintenance check about a minute later or on a
subsequent poll. After resume the next ordinary poll can reconsider eligible held work
under normal throughput and retry limits. Mail has no general seven-day expiry.

## Resolve a partial or uncertain send

Use restricted operational access. The settings page shows aggregate estimates only.
Keep job payloads, recipient details, opaque slots, identifiers, provider responses and
protected keys out of logs, tickets and screenshots.

1. Pause the affected category if duplicate or unsafe delivery is possible. Record
   the time, settings revision, worker versions and counts by job type, status and
   disposition. Check the original event, eligibility, provider acceptance evidence
   and outstanding claims in the restricted systems.
2. For results, inspect the existing delivery intent and follow
   [publication recovery](DEPLOYMENT.md#publication-monitoring-and-recovery).
   Other optional mail freezes opaque recipient slots immediately before the first
   provider call. New attempts can use only still-eligible members of that original set.
3. Use the table below to decide whether automatic work may continue. Escalate
   ambiguous handoffs to the delivery owner. Retain the original evidence under the
   retention policy. Never clear a reservation, change a job status by hand, or use
   a new request to probe whether a message arrived.
4. After reconciliation, check privacy, current eligibility and recipient scope again.
   Resume through a reviewed change. Monitor the next polls and confirm protected work
   still progresses. A new request has its own identity and can reach earlier recipients
   again. Account for prior successes before authorizing any reissue.

| Evidence | Decision |
| --- | --- |
| `Held` | Wait for verified dispatch and current eligibility. A lease expiry or a worker restart alone cannot prove non-acceptance. |
| `Ready` or proven rejection | A still-valid original destination can follow the existing bounded retry policy. |
| `Accepted` | Skip that recipient on retry. Provider acceptance does not guarantee inbox delivery. |
| `Retired` or `Obsolete` | Keep the invalid destination or work out of future sends. |
| `ReissueRequired` | The old report cannot resume. After reviewing any accepted portion, request a new eligible selection if still needed. |
| Abandoned `Reserved`, `Uncertain`, `ReconciliationRequired` or result reconciliation | Stop automatic replay. Verify provider evidence under the original identity. If acceptance remains unknown, leave it unresolved. The same applies to unreadable bindings or older retries without proof of a safe handoff. |

Keep the shared protection key ring available through normal rotation and restore.
An unreadable recipient binding must never be replaced with a fresh one to force
delivery. Cancellation clears the protected matching key. Erasure removes linked
receipts and bindings, and deleting a job cascades to its receipts. Preserve these
controls during recovery. Never restore withdrawn data to complete a send.

## Creation and roster

| Configuration key | Owner | Default | Check | Action and prerequisites | Effect when off |
| --- | --- | --- | --- | --- | --- |
| `Features:CreateStandalone` | Exam operations | On | Creation | Open individual creation and submit `createRefTests`. Covers every standalone batch. | Close new standalone submissions only. Existing list, detail and participant links continue. |
| `Features:CreateBatch` | Exam operations | On | Creation | Create more than one standalone row. Requires `CreateStandalone`. | Reject the entire multi-row request before any title or IHF lookup. One row still works. Sessions have their own rules. |
| `Features:CreateSessions` | Exam operations | On | Creation | Open the session wizard and submit `createExamSession` under both creation permissions. | Keep the directory, roster, progress, consolidated results, corrections, retry and release. |
| `Features:AddSessionEntries` | Exam operations | On | Creation | Add new members to an existing unlocked session, independently of `CreateSessions`. | Block new add commands. Permit authorized receipt replay and a genuine retry of the original failed slot. |
| `Features:SubmitForApproval` | Exam operations | On | Creation | New creations and additions by staff who currently require approval. | Prevent new submissions by staff without approval authority. Existing pending decisions and original-entry retries remain available. |
| `Features:PasteParticipants` | Exam operations | On | Browser | Open and apply the existing participant text importer wherever offered. Requires an eligible destination. | Disable both entry and apply. Preserve typed rows. This is a local tool. The server independently checks batch and destination limits. |
| `Features:SuggestTitles` | Exam operations | On | Read | Title autocomplete and the list’s title suggestions via `refTestTitles`. | Stop lookups, clear suggestions, keep manual title input, current titles and permitted filters by valid IDs. |
| `Features:Templates` | Exam design | Off | Creation | Browse, apply or manage shared setups in an eligible standalone or session creator. Requires the destination and template grants below. | Close the library. Keep saved setups, ordinary creation, existing exams, retries and queued work. |
| `Features:ManageParticipantGroups` | Exam operations | Off | Staff action | Maintain the shared library with view and edit permissions. | Hide management. Keep authorized picker access, retention and rights requests. |
| `Features:ImportParticipantGroups` | Exam operations | Off | Creation | Select contacts in a permitted new standalone test or session. | Hide the picker and reject new group selections. Preserve existing exams and exact session replay. |

### Participant groups

Follow the [rollout and privacy cutover](DEPLOYMENT.md#participant-group-rollout)
before storing contacts. Check catalog version 4 on API and Worker hosts and
assign the [staff grants](SECURITY.md#participant-groups).

| Management | Import | Available to authorized staff |
| --- | --- | --- |
| Off | Off | No library route, maintenance reads, changes or picker. The ordinary creators retain their own controls. |
| On | Off | Maintain contacts without exam access. Picker reads and first exam submissions containing group rows are denied. |
| Off | On | Use the picker in an eligible new creator. Management reads and writes stay closed. |
| On | On | Both workflows, each subject to its own grants. |

Import requires at least one of `CreateStandalone` or `CreateSessions`. Each
operation checks the actual destination, creation grants and approval workflow.
Staff without approval authority need `SubmitForApproval`. With `CreateBatch`
off the standalone limit is one. The session limit stays at 200. Neither control
depends on paste, templates, session additions or optional delivery.
Unavailable settings or unverifiable grants block affected access. A rejected
selection must be removed or selected again in the [creator](PARTICIPANT-GROUPS.md#prepare-a-new-roster).

Use the settings preview, apply and reset workflow for each control. If no destination is
available the import choice stays saved but unavailable. Switching both off leaves the contacts
subject to withdrawal and expiry. It cannot revoke copies already made in an exam. Before retiring
either switch, disable new use, let outstanding work finish, resolve retained data and privacy
obligations, then follow the [retirement steps](#registering-another-capability).

### Shared RefTest templates

The Exam design team owns [#896](https://github.com/handballbelgium-referees/ref-test-management/issues/896).
Follow the [rollout checklist](DEPLOYMENT.md#shared-template-rollout) and
[staff guide](REFTEST-TEMPLATES.md) to verify both creators before activation.
Review the switch after the first enabled sitting. Enable it only when API and Worker
hosts agree on catalog version 4 and the intended staff have live grants. Use the
settings page to review and save a change. **Restore inherited value** follows
`Features__Templates` or the built-in off state. Saving false pins the library off
even when the deployment default later changes, unless an operator locks the key.

The library needs at least one of `CreateStandalone` or `CreateSessions`. Each
operation checks the selected destination, `ref-tests:create` and `templates:view`.
Sessions also require `ref-tests:create-exam-session`. Creators who need approval
require `SubmitForApproval`. Saving, updating or retiring a shared setup also
requires `templates:edit`. The library can retire an outdated setup without IHF.

Fixed selections need `ChooseQuestions`, `LookupQuestions` and `questions:view`.
Individual draws, timed invitations, automatic mail and custom rules retain their
own feature and permission checks. Recheck availability after a lookup and review
any changed defaults before confirming. The library never sends an invitation.

The browser requests `GET /Account/Capabilities?version=4`. Only an unsupported-version
400 allows one retry at version 3. That version includes eligible Templates and omits group actions.
Version 2 and requests without a version retain the original actions. Browser compatibility never
permits settings changes during host drift.

Retire the switch only when the shared library is withdrawn or its replacement
serves both creators, staff have reviewed saved setups and no client relies on
the action. Follow the [switch retirement steps](#registering-another-capability)
before removing its definition.

## Question selection and exam defaults

| Configuration key | Owner | Default | Check | Action and prerequisites | Effect when off |
| --- | --- | --- | --- | --- | --- |
| `Features:SearchQuestions` | Exam design | On | Read | Search autocomplete and `searchQuestionsByNumber` under `questions:search`. | Stop autocomplete calls and direct searches. Exact lookup is separately controlled. |
| `Features:LookupQuestions` | Exam design | On | Read | Exact-number preview and `questionsByNumber` under `questions:view`. | Deny direct lookup. Leave IHF retrieval for existing tests, scoring and released reviews intact. |
| `Features:PasteQuestions` | Exam design | On | Browser | Question text parser and import confirmation require `LookupQuestions` and `ChooseQuestions`. | Disable paste entry and apply. Enforce the underlying lookup and selection on the server. |
| `Features:ChooseQuestions` | Exam design | On | Creation | Explicit `specificQuestionNumbers` or `FIXED` selection in creation and configuration updates. | Deny new fixed selections. Do not silently substitute random questions. Keep original IDs on session additions and retries. |
| `Features:IndividualDraw` | Exam design | On | Creation | Per-user random draws in both creation paths, including `RANDOM_PER_PARTICIPANT`. | Keep the shared random default and separately permitted fixed selections. Honor individual draws already committed for sessions. |
| `Features:RedrawQuestions` | Exam design | On | Staff action | Explicit `RandomQuestions` redraw in the configuration editor. Requires `ChangeConfiguration`. | Reject a redraw even with unchanged count. Keep the existing question IDs for permitted non-draw edits. Baseline random creation is independent. |
| `Features:CustomWindows` | Exam design | On | Creation | Custom opening, last start, relative validity and invitation timing in both creation forms. | Allow the normal reviewed default window and immediate or disabled invitation mode. Reject other schedules and legacy `scheduledAt`. Existing windows keep running. |
| `Features:CustomScoring` | Exam design | On | Creation | Override scoring when creating standalone tests or sessions with the scoring permission. | Retain the read-only preview and saved threshold. Reject overrides even when equal to the current default. |
| `Features:CustomPublication` | Exam design | On | Creation | Override publication timing when creating standalone tests or sessions with the publication permission. | Preserve the read-only default summary, stored rules, manual release and closure evaluation. |

## Staff actions and views

| Configuration key | Owner | Default | Check | Action and prerequisites | Effect when off |
| --- | --- | --- | --- | --- | --- |
| `Features:ChangeConfiguration` | Exam operations | On | Staff action | Pre-start title, question set, count and duration changes through `updateRefTestConfiguration`. | Reject before title creation or redraw. Basic corrections and already approved timers survive. |
| `Features:ChangeNotifications` | Exam operations | On | Staff action | Optional edits to the automation choices of existing attempts. | Block new automation. Authorized staff can still opt out. Required processing continues and an accepted email cannot be recalled. |
| `Features:MoveAttemptWindow` | Exam operations | On | Staff action | Reschedule one attempt and supply replacement dates on reset or revival. | Stop discretionary date changes. Do not invalidate an attempt’s current dates. Preserve the existing deadline extension and timer rules. |
| `Features:MoveSessionWindow` | Exam operations | On | Staff action | Reschedule an existing session before first start under the required grants. | Block group moves. Leave eligible individual corrections to `MoveAttemptWindow`. Never bypass the post-start freeze. |
| `Features:GrantExtraTime` | Exam operations | On | Staff action | Staff `extendRefTestTime` for a new extension. | Block new discretionary extensions only. Keep the approved extra time, grace and live time notifications. Existing accessibility commitments must be served before switching off. |
| `Features:RotateLink` | Exam operations | On | Staff action | Optional `regenerateRefTestToken` and optional soft-reset rotation. | Block discretionary rotation. A mailbox correction still revokes old access. Mandatory rotation within a permitted secure recovery still applies, subject to safe delivery. |
| `Features:SoftReset` | Exam operations | On | Staff action | Soft reset in list, detail or batch. | Reject this reset type only. Keep publication protection, replacement-date rules and the authorized recovery path. |
| `Features:HardReset` | Exam operations | On | Staff action | Hard reset in list, detail or batch. | Reject this type only. If enabled, retain required token rotation, the reopening warning and the ban on erasing a published attempt. |
| `Features:Revive` | Exam operations | On | Staff action | Revive expired attempts in list or detail. | Block revival, including replacement-window variants. Existing started attempts and prior releases remain intact. |
| `Features:DeleteTests` | Exam operations | On | Staff action | Discretionary staff `deleteRefTests` action. | Block staff deletion. Privacy erasure, withdrawal and retention are always available through protected paths. |
| `Features:BulkActions` | Exam operations | On | Staff action | More than one target in an existing staff action such as approval, rejection, reset, revival, deletion or a manual send. | Reject the whole batch. A single eligible action remains available. Report selection, creation, roster operations and session-wide releases keep their own rules. |
| `Features:StaffQuestionReview` | Exam operations | On | Read | Staff questions tab, `refTest.questions` and any equivalent staff answer or solution projection. | Remove the tab, clear cached questions and protect answer IDs in staff queries, mutations and streams. Keep participant questions, authorized aggregate grades and released reviews. |
| `Features:StaffLiveUpdates` | Exam operations | On | Read | Staff `refTestsUpdated` and `refTestUpdated`, including roster invalidation. | Close optional streams. Use authoritative refresh and eviction for stale, deleted or anonymized rows. Do not change participant time or session-lock signals. |
| `Features:AuditBrowser` | Security | On | Read | Audit route, navigation, query, filters, inspect and copy actions. | Stop browsing and clear cached entries. Audit creation, retention and settings recovery continue. |
| `Features:ColumnPreferences` | Exam operations | On | Browser | Optional column menu and saved display preferences on the normal staff list. | Use the standard columns. Preserve local preferences for restoration. The roster layout is unchanged. |

## Invitations and results

| Configuration key | Owner | Default | Check | Action and prerequisites | Effect when off |
| --- | --- | --- | --- | --- | --- |
| `Features:NewAutoInvitations` | Delivery operations | On | Admission | Opt into automatic invitation delivery on a new exam or newly enable it through a notification edit. | Reject new opt-ins. Existing session settings and promised automatic invitations survive approval and rescheduling. |
| `Features:RequestInvitations` | Delivery operations | On | Admission | Manual `sendInvitations`, explicit resends and resend options on edits. | Reject new explicit sends before any token changes. Honor previously committed invitations. |
| `Features:DispatchInvitations` | Delivery operations | On | Dispatch | Actual invitation handoff for both automatic and explicit work. | Hold eligible mail. Refuse new manual invitations and discretionary replacements. Preserve mandatory revocation on correction. Revalidate expiry and current token before resuming. |
| `Features:NewAutoResults` | Delivery operations | On | Admission | Opt into automated results on a new exam or a new notification choice. | Reject new opt-ins only. Honor stored automatic score and review obligations. |
| `Features:RequestResults` | Delivery operations | On | Admission | Manual `sendResults` and staff’s explicit send option wherever supported. | Stop new manual sends. Continue eligible release operations and automated stage planning. |
| `Features:DispatchResults` | Delivery operations | On | Dispatch | Actual score or full review provider handoff. | Hold sends, retain due times and reconcile accepted work. Continue release, coalescing, protected participant access and recovery planning. |

### Correcting an invitation address

To [correct a standalone recipient](SECURITY.md#correcting-a-standalone-recipient),
staff need live `ref-tests:update-details` and must verify the same participant.
Saving a different address always revokes old access, even when `RotateLink`,
`ChangeNotifications` or optional mail is off.

- **Previously sent.** The default save requests no new mail. A replacement needs
  live `ref-tests:send-invitations`, both `RequestInvitations` and `DispatchInvitations`,
  and an eligible pending attempt. Unverified settings block a replacement request.
  If a requested replacement is refused, the whole edit fails. Review the current
  details and choose **Continue without a new invitation** to save the correction.
  Use **Send Invitation** later when eligible.
- **Already queued.** One valid, demonstrably unsent invitation can still go to
  the corrected address. It keeps its manual or automatic intent, hold and
  remaining retry budget. The due time cannot move earlier.
  Disabling `NewAutoInvitations` or `RequestInvitations`
  leaves that commitment in place. Automation alone creates no new commitment.
  Paused or unverified dispatch holds eligible work. The worker checks dispatch,
  current access and the exclusive start deadline again before handoff.
- **Prior handoff unclear.** Follow [delivery reconciliation](#resolve-a-partial-or-uncertain-send)
  before requesting mail. A late acceptance belongs to the old invitation.

## Approvals and staff reports

| Configuration key | Owner | Default | Check | Action and prerequisites | Effect when off |
| --- | --- | --- | --- | --- | --- |
| `Features:NotifyApprovers` | Approval and reporting operations | On | Admission | Stage new optional approval-request notices. | Do not enqueue these notices. Keep pending records, queue visibility for approvers and the approval workflow itself. |
| `Features:DispatchApproverNotices` | Approval and reporting operations | On | Dispatch | Send pending approval-request notices to currently eligible approvers. | Hold eligible requests. Drop obsolete or erased records and never broaden recipients after a partial send. |
| `Features:NotifyDecisions` | Approval and reporting operations | On | Admission | Stage new optional approve/reject notices to the creator. | Keep the decision and invitation transaction. Do not send a retrospective backlog when re-enabled. |
| `Features:DispatchDecisionNotices` | Approval and reporting operations | On | Dispatch | Send previously staged decision notifications. | Hold and recheck the original decision, identity binding and erasure state. Never replay a superseded decision. |
| `Features:RequestReports` | Approval and reporting operations | On | Admission | Create a staff report job with `sendReport` and the configured allowed recipients. | Stop new requests before report lookup or queue writes. Keep authorized on-screen results. |
| `Features:ReportPdf` | Approval and reporting operations | On | Attachment | PDF attachment on staff summary reports. | Omit the staff PDF and logo fetch when unused. Never affect participant review or privacy PDFs. |
| `Features:ReportExcel` | Approval and reporting operations | On | Attachment | XLSX attachment on staff summary reports. | Omit the workbook. If both formats are off, `RequestReports` must also be off. |
| `Features:DispatchReports` | Approval and reporting operations | On | Dispatch | Actual report handoff per recipient. | Block new report requests while paused and invalidate unsent pre-pause report runs. Require an explicit fresh selection and review. |

## Work that stays available

| Protected work | Why it remains available |
| --- | --- |
| Identity, authorization, security checks, host monitoring and settings recovery | Every operation still needs its usual credentials, current grants and other checks. Operators must be able to restore service. |
| Basic lists, detail, session rosters, progress and authorized totals | Staff need to locate and resolve existing work. Existing redaction rules still apply. |
| Approvals, rejection, corrections, receipt replay and retry of original entries | Turning off creation cannot strand pending work. The seven-day retry limit for failed session entries still applies. |
| Required token invalidation and secure access recovery | A pause cannot expose credentials or weaken token security. Restore delivery before actions that need a replacement link. |
| Opening, last start, resume, time extension already granted, session locking, submission grace, expiration and completion | An issued exam keeps its window and timer. |
| IHF questions for existing tests, grading and frozen policies | Official answers, confirmed draws and saved scores must stay consistent. |
| Closure, disclosure checks, owed manual release and access to released results | A customization setting cannot publish withheld data or retract released information. |
| Participant language, question navigation, answer controls and accessibility | Participants must be able to complete a timed exam with their invitation link. |
| Privacy notice archive, confirmation and pending start checks | Keep [mandatory notice checks](#mandatory-privacy-notice-checks) independent of optional settings and the settings store. |
| Consent, export, withdrawal, challenges, erasure, privacy mail and retention | Privacy workflows keep their existing eligibility, rendering, expiry and retry rules. |
| Audit recording, redaction, essential job processing and monitoring | Suspending browsing or dispatch cannot suppress evidence or cleanup. |
| Shared navigation, required updates, privacy links, translations and accessibility | Essential application controls remain usable across devices and languages. |

## Registering another capability

When a future optional capability ships, start it disabled. Document a protected exception
if switching it off would break an obligation. Add the owner, dependencies, impact,
retirement criteria, access checks and tests alongside the catalog entry. Include both
states, direct calls, stale clients, mixed settings changes, failed reads, active exams,
queued work and recovery. Update the [configuration matrix](APPLICATION-SETTINGS.md#configuration-matrix)
and this guide together. Review activation only after all consuming hosts have compatible code.

1. Attach the source issue, purpose, owner, default, dependencies, activation point,
   disabling behavior, review milestone, replacement path and rollback. Record and
   test the reason for any protected operation.
2. Append a stable ID to `SettingId` and an immutable `FeatureCatalog` definition.
   Update `FeatureImpact`, dependencies, validation, the settings matrix and the
   existing group renderer in English, Dutch, French and German. Check persisted
   payload capacity, mixed-version readers, locks, reset, review and audit.
   Increment the catalog version for changed semantics.
3. Inventory GraphQL roots and revealing fields, HTTP routes, links, actions,
   streams, attachments, jobs and retries. Enforce each boundary in the API and
   worker. Only add an action to `StaffCapabilities` when its caller needs the hint.
   Classify each client operation by name and kind in `staff-transport.ts`. Use the
   shared [staff route declaration](SECURITY.md#route-guards) for private views.
   Keep local tools paired with enforceable server checks.
4. Extend `FeatureCoverageTests`, `FeatureDocumentationTests` and
   `feature-coverage.spec.ts` with executable cases. Include authorized and denied
   requests, both states, missing settings, stale clients, mid-operation changes,
   active exams and recovery. For delivery, separate intake and dispatch and test
   cancellation, duplication, partial acceptance and reconciliation.
5. To retire a switch, stop new admission, settle commitments, restore inheritance
   and remove locks and deployment keys on compatible hosts. Verify old consumers
   have gone before removing the definition in a later release. Never reuse an ID.

### Roadmap integration

These are adoption rules for later issues. None of the following proposals adds a
deployment key until its implementation ships. A build dependency only becomes a
runtime prerequisite where the workflow actually uses it.

The [template reuse boundary](REFTEST-TEMPLATES.md#reuse-by-later-features)
separates the draft mapper and question selection specification from the staff
library. Keep group and import data outside these reusable settings.

For deployment-specific wording (#945), publish a complete new edition. Collection
records (#946) can reuse the public edition, version, effective date and translation
without requiring an exam. Record source, delivery date, any exception and authority
separately. An exam choice cannot establish that information was supplied at collection.
Future event delivery (#930) may prompt a fresh read but cannot confirm a choice.

| Issue | What the future control must preserve |
| --- | --- |
| [#930](https://github.com/handballbelgium-referees/ref-test-management/issues/930) Cross-device updates | Reuse the verified viewer, cancellable request lifetime, stream cleanup and operation inventory. Extend stale-response tests to cross-device events, Redis, worker delivery and latency. Keep sign-in values out of events. Session isolation must work even when delivery stops. |
| [#899](https://github.com/handballbelgium-referees/ref-test-management/issues/899) File import | Separate file parsing from text paste. Reuse the [roster preview](PARTICIPANT-GROUPS.md#reuse-for-file-import) and destination limits. Keep file-only use independent of both group controls. |
| [#907](https://github.com/handballbelgium-referees/ref-test-management/issues/907) Duplication | Reuse the draft mapper with independent grants and a separate switch. Check source and destination. Require a choice for unknown draw modes. Exclude links, notice confirmations, answers and activation side effects. |
| [#901](https://github.com/handballbelgium-referees/ref-test-management/issues/901) Retakes | Gate new attempts and check eligibility. Require each new attempt's own notice confirmation. Preserve linked history, prior scores, releases and attempts in progress. |
| [#908](https://github.com/handballbelgium-referees/ref-test-management/issues/908) Delivery management | Separate inspection from retry. Respect category admission, dispatch, consent and receipt state. Keep reconciliation available. |
| [#900](https://github.com/handballbelgium-referees/ref-test-management/issues/900) Reminders | Separate new requests from dispatch. Require a delivered invitation and a still-open start window. |
| [#912](https://github.com/handballbelgium-referees/ref-test-management/issues/912) Filtered selection | Control server expansion beyond loaded pages. Recheck filters, target actions and applicable bulk restrictions. Keep ordinary selection. |
| [#909](https://github.com/handballbelgium-referees/ref-test-management/issues/909) Bulk editing | Require the bulk operation and each underlying edit. Require filtered selection only for that mode. Reject stale reviews. |
| [#904](https://github.com/handballbelgium-referees/ref-test-management/issues/904) Dashboard | Check routes, aggregates, subscriptions and caches. Preserve operational lists, session monitoring and disclosure rules. |
| [#906](https://github.com/handballbelgium-referees/ref-test-management/issues/906) Question statistics | Authorize cohort and retake aggregates independently of dashboard visibility. Keep individual answers private. |
| [#914](https://github.com/handballbelgium-referees/ref-test-management/issues/914) Scheduled reports | Separate scheduling and dispatch. Allow cancellation and recheck formats, recipients, consent, release and pauses for each run. Never catch up historical sends automatically. |
| [#916](https://github.com/handballbelgium-referees/ref-test-management/issues/916) Difficulty estimates | Require comparable authorized samples and sufficient evidence. Keep official grading unchanged. |
| [#911](https://github.com/handballbelgium-referees/ref-test-management/issues/911) Review markers | Bind the participant choice to the attempt and preserve granted use on resume. Keep navigation and answers available. |
| [#913](https://github.com/handballbelgium-referees/ref-test-management/issues/913) Certificates | Separate issuance and dispatch. Check recorded pass, retake status, release, withdrawal, receipts and supersession. Preserve legitimate access to earlier documents. |
| [#915](https://github.com/handballbelgium-referees/ref-test-management/issues/915) Accommodations | Restrict only safe new assignments. Preserve approved time, reading aids, keyboard use, contrast and zoom. |
| [#910](https://github.com/handballbelgium-referees/ref-test-management/issues/910) Balanced generation | Gate new allocations separately. Require verified IHF rule metadata, preserve format 1 setups and recheck availability on application. Keep confirmed draws unchanged. |
| [#917](https://github.com/handballbelgium-referees/ref-test-management/issues/917) Official references | Require upstream support and a released review. Check responses and documents without retracting prior results or inventing missing references. |
