# Security & Permissions

This document describes the task-based permission system used by the RefTest Management Platform.

## Overview

The application uses **Auth0** or **Keycloak** for authentication (selected by `Identity:Provider`) and a **task-based permission system** for authorization. Each protected GraphQL operation requires a named permission. Some changes within an operation require additional grants. The active provider supplies effective permissions through the Auth0 Management API or [Keycloak client roles](KEYCLOAK.md) on the configured API audience. Authorization receives these as `permissions` claims.

The backend enforcement lives in the `RefTestManagement.Security` class library. The Angular frontend uses a `PermissionsService` and a `HasPermission` structural directive for reactive, signal-based UI control.

## Mail destinations

Every normal host takes a fixed [deployment snapshot](CONFIGURATION.md#emailtrust). Request
headers, forwarded hosts, saved settings, legacy job URLs and caller arguments cannot select
a destination. The sender uses the current approved application origin at delivery.

| Route | Access control |
| --- | --- |
| `/ref-test?lang=…#…` | Existing participant token and exam eligibility checks |
| `/privacy/export-confirmation?lang=…#…` | Export challenge and mailbox verification |
| `/privacy/withdrawal-confirmation?lang=…#…` | Withdrawal challenge and mailbox verification |
| `/ref-tests?status=PENDING_APPROVAL` | Authenticated staff with current permissions |

Participant credentials stay in the fragment. The language and fragment are escaped independently
before HTML encoding. Results add no separate access link. Only the single HTTPS POST to
`https://api.brevo.com/v3/smtp/email` carries the provider credential. Both mail and logo
clients retain platform certificate checks, refuse redirects and disable automatic cookies.

Restrict access to deployment configuration and independently review trust changes. Control of
the process environment permits changes to both the candidate and approval. Operators remain
responsible for DNS ownership, proxy rules, certificate management, egress and provider link
tracking. Follow the [rollout and recovery checklist](DEPLOYMENT.md#trusted-mail-destinations).

## Audit records and privacy redaction

Meaningful RefTest changes are recorded as append-oriented audit events. The event stream is not
strictly immutable: privacy erasure and retention cleanup replace known personal-data values in
event payloads with `***`. Erasure also replaces the actor name/email on participant-attributed
events; retention cleanup redacts actor name/email on expired rows and archives them instead of
deleting them. Event type, time, and other non-sensitive accountability details remain.

New `RefTestPrivacyNoticeAccepted` and `RefTestPrivacyNoticeAcknowledged` events
use a participant actor even when the browser also has a staff cookie. Their change
data contains only the version and language. The system event `PrivacyNoticePublished`
identifies the public edition, version and effective date. It records publication,
which may precede activation. Keep historical events under their existing access
and redaction controls. See [retained evidence](PRIVACY.md#notice-evidence-after-erasure)
and [private follow-up](PRIVACY.md#staff-assisted-requests-correction-erasure-and-export-support)
for disputed or unattributable records.

## Data Protection key ring

The API and Worker share ASP.NET Core Data Protection keys through the `DataProtectionKeys` table
in their common application database and use the same `RefTestManagement` application name. This
key ring protects cookie and participant credential material across process restarts and host
boundaries. Testing and production must use separate databases/key rings.

Azure App Service deployments set `Hosting:Provider=Azure`, which wraps persisted key XML with an Azure Key
Vault key using the host's managed identity. Grant the system-assigned identity (or configured
user-assigned identity) the **Key Vault Crypto User** role, configure an HTTPS versionless key
identifier, and retain old Key Vault key versions while stored Data Protection keys still refer to
them. Use the local adapter only for development; another provider must supply an equivalent key
encryption adapter before deployment. Never commit Data Protection key material or identity
credentials.

## Azure identity and database access

Azure App Service can use its managed identity with the Azure Data Protection adapter and Key
Vault. Configure identity permissions and database access in the Azure environment; this repository
does not provision Azure resources. Keep application database credentials separate from
administrator credentials and require TLS certificate validation for remote database connections.

## npm Dependency Audit Gate

The pull-request, beta-release, and stable-release validation workflows run
`scripts/check-npm-audit.mjs` against both the repository-root and Angular dependency trees.
Critical advisories block validation. High and lower severities are non-blocking. The check does
not exempt peer, development, optional, direct, or transitive dependencies.

Exceptions are recorded in `.github/npm-audit-exceptions.json` and must match the advisory's
numeric npm ID, GHSA ID, or CVE ID. Each exception requires a rationale of at least 20 characters,
an owner in `@user` or `@org/team` form, and a valid `expiresOn` date (`YYYY-MM-DD`). The expiry
date remains valid through that UTC date; expired, malformed, duplicate, and unused entries fail
validation. An advisory without an exact, valid exception remains blocking, and unlisted new
advisory identities cannot be implicitly accepted. Keep the policy empty unless a specific
advisory exception is reviewed and necessary; resolve the dependency issue instead whenever
possible.

---

## Auth0 Setup

This section applies when `Identity:Provider` is `Auth0`. For Keycloak, see [KEYCLOAK.md](KEYCLOAK.md).

### 1. Enable RBAC on your API

1. Go to **Auth0 Dashboard → Applications → APIs**
2. Select the API that your application authenticates against
3. Open the **Settings** tab → scroll to **RBAC Settings**
4. Enable **"Enable RBAC"**
5. **"Add Permissions in the Access Token"** is optional for this application: authorization uses current Management API grants, not a possibly stale JWT permission claim. Enable it only if another consumer needs it.
6. Save

### 2. Register permissions on the API

On the same API → **Permissions** tab, add each permission string listed in the [Permission Reference](#permission-reference) below.

### 3. Create roles and assign permissions

1. Go to **User Management → Roles** → create a role (e.g. `Admin`, `Viewer`)
2. On the role → **Permissions** tab → add permissions from your API
3. Go to **User Management → Users** → select a user → **Roles** tab → assign the role

### 4. Verify the token

Ensure the access token is a signed JWT for the API **audience** configured by the application. The application does not use a JWT `permissions` array as its authorization source; it reads the user's current effective grants from the Management API.

The OIDC `ClientId` identifies the browser application used for sign-in and sign-out; it is not
the API audience. `Audience` identifies the API resource server and is used to validate bearer
tokens and scope the effective permissions resolved from Auth0.

---

## Keycloak Setup

This section applies when `Identity:Provider` is `Keycloak`. Full setup is in [KEYCLOAK.md](KEYCLOAK.md).

Each permission string in the [Permission Reference](#permission-reference) is a client role on the
resource client identified by `Identity:Keycloak:Audience`, with the same name as the permission (for example `ref-tests:view-list`).
Users receive permissions through direct client role mappings, through group client role mappings
(including the roles of ancestor groups), or through composite roles. The API reads these from the
Keycloak Admin API, expands composite roles transitively, and treats a disabled or missing user as
unauthorized.

---

## Permission Reference

### Special Permissions

| Permission   | Description                                                                    |
| ------------ | ------------------------------------------------------------------------------ |
| `superadmin` | Grants ordinary permission checks. Private mailbox review requires its own explicit permission. |

### RefTests

| Permission                        | Protects                                          | Type     |
| --------------------------------- | ------------------------------------------------- | -------- |
| `ref-tests:create`                | `createRefTests` mutation                         | Mutation |
| `ref-tests:create`                | `publicationDefaults` and `examCreationDefaults` for the selected scope, with live verification | Query |
| `ref-tests:configure-publication` | Additional live grant for `publicationOverride` on `createRefTests` or `createExamSession` | Mutation input |
| `ref-tests:publish-results` | `previewRefTestPublication`, `previewExamSessionPublication`, `publishRefTestResults`, `publishExamSessionResults` with the [release checks](#releasing-results) | Query and mutation |
| `ref-tests:configure-scoring`     | Additional live grant for an explicit scoring override on `createRefTests` or `createExamSession` | Mutation input |
| `ref-tests:create-exam-session`   | `createExamSession` mutation, also requires `ref-tests:create` | Mutation |
| `ref-tests:add-exam-session-entries` | `addExamSessionEntries` mutation, also requires creation and session read access | Mutation |
| `ref-tests:retry-exam-session-entries` | `retryExamSessionEntries` mutation, also requires creation and session read access | Mutation |
| `ref-tests:delete`                | `deleteRefTests` mutation                         | Mutation |
| `ref-tests:update-details`        | `updateRefTestDetails` mutation                   | Mutation |
| `ref-tests:update-configuration`  | `updateRefTestConfiguration` mutation             | Mutation |
| `ref-tests:update-notifications`  | `updateRefTestNotificationSettings` mutation      | Mutation |
| `ref-tests:extend-time`           | `extendRefTestTime` mutation                      | Mutation |
| `ref-tests:regenerate-token`      | `regenerateRefTestToken` mutation                 | Mutation |
| `ref-tests:reset`                 | `resetRefTests` mutation                          | Mutation |
| `ref-tests:revive`                | `reviveRefTests` mutation                         | Mutation |
| `ref-tests:reschedule`            | `rescheduleRefTest` with `ref-tests:view-detail`, also required for replacing a closed window on single reset or revival | Mutation |
| `ref-tests:reschedule-exam-session` | `rescheduleExamSession` with `ref-tests:view-exam-session` and `ref-tests:view-list` | Mutation |
| `ref-tests:approve`               | `approveRefTests` / `rejectRefTests` mutations    | Mutation |
| `ref-tests:send-invitations`      | `sendInvitations` mutation                        | Mutation |
| `ref-tests:send-results`          | `sendResults` mutation                            | Mutation |
| `ref-tests:send-report`           | `sendReport` mutation                             | Mutation |
| `ref-tests:view-list`             | `refTests` query + `refTestsUpdated` subscription | Query    |
| `ref-tests:view-exam-sessions`    | `examSessions` query, also requires `ref-tests:view-list` | Query |
| `ref-tests:view-exam-session`     | `examSession` query, also requires `ref-tests:view-list` | Query |
| `ref-tests:view-detail`           | `refTest` query + `refTestUpdated` subscription   | Query    |
| `ref-tests:view-detail-questions` | `questions` field on `RefTest` (detail page)      | Query    |
| `ref-tests:view-titles`           | `refTestTitles` query                             | Query    |
| `ref-tests:*`                     | Wildcard — grants all `ref-tests:*` permissions   | Wildcard |

**Exam session submissions.** Creating a sitting, adding rows and retrying an entry each require
their own permission and `ref-tests:create`.
Adding or retrying entries also requires both `ref-tests:view-exam-session` and
`ref-tests:view-list`. Each required grant must pass the cached and live checks on every
submission, including a replay. The existing namespace wildcard and superadmin rules apply.
The directory permission alone cannot authorize an action on a session.

The server derives the organizer from the staff principal. A creation command can bypass the
approval queue only when the caller also holds `ref-tests:approve` and the live permission
check confirms it. Otherwise creation requires approval and stages no invitations. Each
submission checks approval again. A replay returns the original receipt without changing
the prior approval decision.

Confirm at most 200 reviewed rows and 200 questions per request. Creation sets the shared
defaults. An addition requires the current session version and an open roster. A retry requires
the failed entry IDs, their current versions and the original participant details. It cannot
replace a RefTest, change defaults or insert a new row. Incorrect matches trigger a shared
per-entry cooldown capped at five minutes and at the original seven-day deadline.

Use a fresh request ID for each new action. On a lost response, replay the identical
session request, including the original ID, row keys, schedule and reviewed scoring
and publication inputs. Authorization runs before receipt lookup, including the override grant when
applicable. If that grant was revoked, preserve the unconfirmed request and reconcile
the original submission before creating anything else. An authorized replay of committed
work returns the original receipt even after the deployment defaults change.
A committed `examSessionReceipt` contains the session ID, committed version, accepted
and failed counts, replay flag, and each original row key, entry ID and optional failure code.
It contains no participant details, scores, credentials or retry checks. The public participant
credential exchange remains `createRefTestSession` and has no staff permissions.

| Command error | Client behavior |
| --- | --- |
| `EXAM_SESSION_INVALID` | Correct the invalid inputs before submitting a new action. |
| `EXAM_SESSION_LOCKED` | Stop adding rows and refresh the roster. |
| `EXAM_SESSION_STALE` | Reload the session and review the current versions and request keys. |
| `EXAM_SESSION_RETRY_UNAVAILABLE` | Refresh retry eligibility. This response does not distinguish an expired check, mismatch, cooldown or unavailable entry. |
| `EXAM_SESSION_RETRYABLE` | Treat the outcome as unconfirmed, just as for a lost network response. Resubmit the same action with the same request ID and row keys. Never infer failed entries from a missing receipt. |

**Exam session reads.** Both operations require an authenticated staff principal with the
operation's own permission and `ref-tests:view-list`. Existing `ref-tests:*` and superadmin
rules apply. Granting access to the directory does not grant access to individual sessions.
The directory exposes only the sitting ID, name, title, creation time and roster lock.
The detail query accepts a session UUID and includes settings and a paged roster. Participant
credentials grant neither permission. Session types have no global node or participant lookup.
The session detail includes the default schedule, each active attempt's effective schedule and
override indicator, and the delivered invitation count across pages. These fields grant no
access to grades or questions. The individual detail includes the attempt version.

The `roster` connection includes a `summary` over the entire session, independent of the page.
It exposes operational status counts, uncreated entries and a combined excluded count. Removed
entries are counted separately for reconciliation and omitted from the page. Erased entries
have no name, address, RefTest link, retry details or scores. Both connections use fixed
ordering, default to 20 items and accept at most 100. Their cursors use only creation or
submission time, roster position where applicable, and an ID. Neither connection accepts
client filters, grouping or sort keys.

The page and its summary share one database transaction. If a first start, addition or retry
changes the header version between the detail lookup and the roster read, the query returns
`EXAM_SESSION_CHANGED`. Refresh the detail query before displaying the roster or acting on it.

The existing RefTest detail policy requires `ref-tests:view-detail` or
`ref-tests:view-detail-questions` for `percentage`, `questionScore`, `answerScore`,
`questionTotal`, `answerTotal`, `gradedCount`, `meanPercentage`, `withdrawnCount` and `anonymizedCount`.
Only eligible completed attempts with a recorded percentage contribute to the mean.
The same detail policy protects `RefTest.scoringPolicy`, `RefTest.scoringOutcome` and the
roster's per-attempt `passingPercentage` and `scoringOutcome`. Operational session viewers
can see the session's configured rules. These defaults cannot establish a historical verdict.
No global subscription, filter or sort exposes the stored policy or decision.

**Staff publication fields.** `RefTest.publication` requires live `ref-tests:view-detail`,
including through a node lookup. A grouped attempt and `ExamSession.publication`
also require live `ref-tests:view-list` and `ref-tests:view-exam-session`. The
attempt shows its saved rules, release times, triggers, cycles and blocking reasons.
The sitting shows aggregate counts, deadlines, close status and prior key exposure.
These reads confer no power to publish. A changed version requires a fresh read.

The participant link and session-token checks also apply to `ParticipantRefTest.passingPercentage`
and `scoringOutcome`. Both fields are null before an eligible completion. An unknown
historical policy yields no threshold. No staff metadata or internal completion identifier
is exposed. Email status never grants access to the result or to correct answers.
Credential lookup, notice acceptance, start, progress, completion and revisit share the
same publication projection. A completed attempt needs recorded consent, its current
completion and release stamps, and active membership when grouped. Until score release,
points, percentage, `answerTotal`, threshold and outcome stay null. The required
`questionTotal` stays zero. The configured exam length remains visible.
Until review release, completed selections, progress, question and answer identifiers,
numbers and correctness are withheld without fetching the key. A running participant
can answer questions without seeing official correctness. `scoreAvailability` and
`reviewAvailability` distinguish `PENDING`, `RELEASED` and `UNAVAILABLE` independently.
An empty set of questions after review release means the participant can retry loading
the review. No participant login or ID-only credential is issued.

`specificQuestionNumbers` and `sharedQuestionIds` require `ref-tests:view-detail-questions`.
Session permissions confer no question, reporting, approval or update rights.
`RefTest.canEditParticipantDetails` requires both `ref-tests:view-detail` and
`ref-tests:update-details`. It is false for linked, anonymized, in-progress or completed
attempts. The update handler independently enforces the identity restriction.

The `RefTest.questions` field requires `ref-tests:view-detail-questions`; `ref-tests:view-detail`
alone does not expose question content or its nested identifiers. The shared `Question.id` field
also accepts the existing `questions:search` and `questions:view` permissions for their direct
question queries. The detail policy also protects `wrongQuestionIds`, `wrongAnswerIds`,
`selectedAnswerIds`, `currentQuestionIndex` and `resultsSent`.

**Staff subscription fields.** The same detail policy protects `RefTestCompleted`
scores, totals, percentage, language and selection IDs, `RefTestCreated.resultsSent`
and `RefTestResultSent.sentAt`. Only the individual stream carries selected IDs.
List-only viewers receive a completion summary without result values. The global
stream checks detail rights live for completion and result delivery events.

`RefTestPublicationChanged.id` and `ExamSessionPublicationChanged.sessionId` are
refresh hints only. Publication events require live detail access in addition to
the stream grant. Grouped changes require live session detail and list access,
including on the individual stream. Reload the protected query to see current state.

The `refTestTimeExtended` subscription is public for participants who need to see time
extensions in real time. It requires the participant credential (`token`: the invitation or
session token) and resolves the RefTest from it; a RefTest ID alone grants no access. A
malformed, stale, unknown, or anonymized credential yields an empty stream.

Both standalone and exam session creation verify approval privileges live before
allowing a batch to bypass approval. If that grant cannot be confirmed, the batch
awaits approval and no participant invitations are queued.

**Staff schedule changes.** Both review and confirmation require the complete set of live
permissions in the table. The usual namespace wildcard and superadmin rules apply. Creation,
approval, configuration and read grants alone cannot authorize an edit. Staff may change a
standalone attempt individually. Before the first start, edit the whole sitting. After the
first start, its defaults stay locked and only individual unstarted attempts may change.
Rescheduling a pending approval or rejected attempt requires a separate approval action
before it can be used. An expired record must go through the revival flow.

Submit the target ID, `expectedVersion` and the complete schedule without a
`previewFingerprint` to review the old and new times, scope and delivery warning. This step
writes nothing. For confirmation, return the fingerprint with the same proposal. The server
checks the current versions, eligible attempts, delivery state and relevant jobs across the
entire sitting. A fingerprint never grants access. A stale review requires a fresh read and
confirmation. Omitting the opening requests the server time at confirmation. An unchanged
elapsed opening may be retained when moving the cutoff. Historical subsecond times are shown
and audited at their original precision and round up when stored in a new schedule.

| Schedule response | Staff action |
| --- | --- |
| `REFTEST_SCHEDULE_INVALID` | Correct the proposed window, zone, offset or invitation timing. |
| `REFTEST_SCHEDULE_CLOSED` | Reload the attempt or sitting and check which actions are still available. |
| `REFTEST_SCHEDULE_CONFLICT` | Refresh the target and review all changes again. |
| `REFTEST_SCHEDULE_BUSY` | Wait for the in-flight delivery to finish and review its outcome. |
| `REFTEST_SCHEDULE_FORBIDDEN` | Clear the unavailable target. GraphQL can also reject the operation before execution. |
| `REFTEST_SCHEDULE_REPAIR_REQUIRED` | Resolve the missing or invalid pending invitation through the separately authorized invitation controls. |

Saving changes the schedule, its audit events and affected pending invitations in a single
transaction. The audit stream records the actor, target, time, old and new dates, zone,
revision and individual override status. A pending manual send retains its intent even if
automatic mail is disabled. Schedule edits never rotate credentials or resend delivered
invitations. When `deliveredCount` is positive, notify those participants of the revised
times. Their existing links show the updated schedule.

After commit, `RefTestRescheduled` supplies only the attempt ID on the existing detail
and list subscriptions. `ExamSessionRescheduled` supplies only the session ID on the list
stream after fresh list and session-detail checks. Re-read the authorized data when an
event arrives. If `applied` and `refreshFailed` are both true, the write succeeded.
Refresh the views without resubmitting the change.

The live reset or revive policy still applies when a replacement schedule is supplied.
Replacing a closed window also requires the live `ref-tests:reschedule` grant and the
current attempt version. A bulk request cannot replace dates. The audit entry records
the actor, attempt and schedule change in the same transaction. The new grant alone
cannot reset a test, approve it or change a session's defaults.

A change that reopens a closed sitting requires `acknowledgeReopening` with the
current schedule preview or, for a reset or revival, the returned
`reopeningFingerprint`. A stale warning requires a fresh review. Affected bulk
entries require individual confirmation. A new cycle preserves existing releases
and the prior key exposure warning even if the original recipient was erased.
Neither reset type can clear a published score. An eligible unpublished reset
invalidates the old completion and its pending work.

An update to notification preferences or a token that queues a new invitation
also requires live `ref-tests:send-invitations` permission. A closed
start window blocks invitation delivery. An authorized manual send rotates the link
and respects any planned dispatch time, even if opening is later.

#### Correcting a standalone recipient

`updateRefTestDetails` requires live `ref-tests:update-details`. Submit the displayed
`expectedVersion` with every edit. A missing or stale value returns `RECIPIENT_STALE`,
so older clients must refresh. The server compares trimmed addresses using invariant
uppercase and ordinal equality. Equivalent edits preserve stored spelling, access,
notice acceptance and delivery state. They cannot request a replacement.

For a different mailbox, verify the same participant and set `confirmSameParticipant`.
The default is false. Missing confirmation returns `RECIPIENT_CONFIRMATION_REQUIRED`.
Only never-started standalone attempts can change mailboxes. Linked, running, completed
and anonymized attempts remain protected. Uncertain history, prior starts, resets,
outstanding verified withdrawals and undelivered verified exports trigger private
review. A `RECIPIENT_REVIEW_REQUIRED` conflict saves nothing. Treat the old invitation
as potentially usable and contact the privacy owner promptly under the
[restricted procedure](GDPR/GDPR-DSAR-PROCEDURE.md). Never record case details in Git.

Committing a mailbox change renews the credential, clears the current sent marker,
ends prior participant access and resets current notice acceptance, even with
optional mail and discretionary rotation disabled. The operation retires unverified
challenges for both addresses and retains approval, schedule and grading.
It carries one demonstrably unsent commitment with its existing authority, timing,
retry limits and dispatch controls. Staff may explicitly set `resendInvitation` for
a delivered invitation on an eligible pending attempt. It defaults to false. A new
request also requires live `ref-tests:send-invitations`, `RequestInvitations` and
`DispatchInvitations`. A refusal rejects the entire selected action. Refresh before
making another decision after a lost response. Never replay the mutation automatically.

The optional `RefTest.recipientCorrectionOutcome` requires both `ref-tests:view-detail`
and `ref-tests:update-details`. Only a successful mutation populates it. `UNCHANGED`
means the mailbox is unchanged. `REVOKED` means no new mail. `REQUESTED` and `CARRIED`
mean queued work. `AWAITING_APPROVAL` and `INELIGIBLE` retain the current lifecycle
restrictions. `RECONCILIATION` means the correction committed but staff must privately
check prior delivery before requesting mail. No staff field returns the credential.

The commit prevents new reservations for the old invitation. An earlier reservation
can still result in mail with an unusable link. Its receipt remains tied to that
invitation and cannot mark the replacement sent. Follow the
[invitation controls](FEATURE-TOGGLES.md#correcting-an-invitation-address) and
[private review guidance](PRIVACY.md#correcting-a-standalone-exam-address).

#### Releasing results

Both preview and confirmation require live `ref-tests:publish-results` and
`ref-tests:view-detail`. Session operations also require `ref-tests:view-list`
and `ref-tests:view-exam-session`. An individual operation cannot target a session
member. Any release that includes answers requires `ref-tests:view-detail-questions`,
including a manual score that unlocks an automatic review. Send, approve, create and
configure permissions alone cannot release results.

The server binds a five-minute confirmation to the authenticated subject, scope, action,
cycle, active cohort, versions, delivery settings and existing releases. Review all pages
before confirming. A changed roster or new completion invalidates the preview. Excluded
entries contribute only to counts. A confirmation covers only the reviewed eligible
attempts. Retry an uncertain response with the same request ID and fingerprint.
The server checks grants again before replaying a receipt and rejects reuse for
a different action. Release facts, audit, receipt and email intents commit together.
Audit records distinguish staff and automatic actions by trigger, time, target and
cycle. A staff refresh failure does not roll back an already committed release.

The separate live `ref-tests:send-results` grant queues only released content and
reports withheld scores per attempt. Supply the same `requestId` when retrying
`sendResults` after a lost response. Its `successfullySent` count records accepted
requests for processing. Check provider acceptance separately. The live
`ref-tests:send-report` grant permits a report only when no selected completed
attempt has a withheld score. Publication itself can schedule automatic notices
under the saved notification preferences. [Delivery checks](CONFIGURATION.md#result-publication)
apply even to a caller who holds all grants.

**Publication at creation.** Creators can confirm the current defaults without another
grant. Assign `ref-tests:configure-publication` separately to staff who may set an
explicit score and review rule, even if those values match the defaults. Both the
cached and live grants must allow the override. The API checks the values and revision
of `expectedPublicationDefaults` before drawing questions. Older clients that omit
both inputs receive the current defaults. The original decision remains in force
through approval, additions and retries. A creation grant alone cannot publish results.

#### Contracts for future result features

The following consumers must preserve the [publication rules](../README.md#publishing-results).
These integration requirements describe future work.

| Consumer | Required behavior |
| --- | --- |
| Admin settings (#905) and templates (#896, #907, #910) | Use revisioned defaults for future confirmations. Copy only the rule pair and revalidate scope and permissions. Never copy release times, close records or recipients. |
| Retakes (#901) | Bind each release to one completion. Preserve the first attempt and choose the effective result separately. |
| Notifications (#908) | Inspect delivery intents by completion and content. Retry only eligible failures after checking provider acceptance. |
| Scheduled reports (#914) | Use the durable session and cycle close record. Check score release separately. A reopened cycle must avoid replaying earlier recipients. |
| Certificates (#913) | Require an active completion, an explicit saved pass and a published score. Review and email status are independent. |
| Internal analysis (#904, #906, #916) | Enforce staff permissions separately from participant access. |
| Exam changes (#909, #915) | Preserve confirmed rules and include extensions in the running-attempt check. |

**Official references (#917).** At upstream revision `8c53a81d`, the
[IHF schema](https://github.com/KristofGilis/api-ihf-rules-questions/blob/8c53a81dc65005b01d86b274d2381d02a9ce44e0/IHF.Rules.Questions.Api/schema.graphql#L201-L241)
lists question ID, number, rule ID, `ruleReferences` and `ruleReferenceTranslations`.
The [resolver](https://github.com/KristofGilis/api-ihf-rules-questions/blob/8c53a81dc65005b01d86b274d2381d02a9ce44e0/IHF.Rules.Questions.Application/Questions/QuestionNode.cs#L99-L120)
tries the requested language, English, then another available translation. The
[English importer](https://github.com/KristofGilis/api-ihf-rules-questions/blob/8c53a81dc65005b01d86b274d2381d02a9ce44e0/IHF.Rules.Questions.Tooling/Extracts/ExtractEnglish.cs#L68-L80)
matches by question number. The inspected question and answer types had no dedicated
explanation field. Verify the deployed schema, official provenance, language coverage
and historical revisions before use. Bind by official item IDs, never display position.
Any future references, explanations, downloads or attachments revealing answers
require the same released review. This release adds no IHF content.

#### Reviewing scoring settings

**Scoring at creation.** Only a staff creator with both the cached and live
[`ref-tests:configure-scoring` grant](#assigning-scoring-permissions) can
set `scoringOverride`, even when it matches the defaults. This grant does not bypass exam
approval. The API compares `expectedScoringDefaults` with verified server values before
creating records. Confirmed policies are audited and immutable. Roster additions and
failed-entry retries inherit the session policy under their existing permissions. They
cannot submit overrides. A creator using defaults needs no additional grant.

The public `scoreConfiguration` query returns only the six [effective scoring defaults](CONFIGURATION.md#scoreconfiguration).
Live creators can query `examCreationDefaults(inSession)` for the relative validity, scoring rules,
publication choices and a marker covering just those values and the selected scope. The optional
`expectedCreationMarker` on new standalone and session submissions detects an obsolete review
before creation. It grants no permissions. The settings source, locks and worker status are private.
Already accepted session receipts continue to replay with their original policies.
The UI fetches them afresh and sends all six as `expectedScoringDefaults` on both
creation paths. A custom request also sends all five editable values in
`scoringOverride`. The server fixes `correct` at +1 and supplies the policy origin,
version and freeze time. Older clients that omit both inputs receive the current
validated defaults. A client cannot supply a verdict.

| Response | Staff action |
| --- | --- |
| `REFTEST_SCORING_STALE` | Reload the defaults, review the effective rules and confirm again. |
| `REFTEST_SCORING_FORBIDDEN` | Check effective grants. For a rejected new request, remove the override and review defaults before confirming. For an unresolved replay, keep the original request intact. |
| `REFTEST_SCORING_INVALID` | Correct the invalid or incomplete rules and review them again. |
| Lost standalone response | Check which RefTests exist before creating more. Standalone batches have no session replay key. |

`createRefTests` accepts at most 200 users and 200 questions per request. Larger requests fail
with the GraphQL error code `REFTEST_BATCH_TOO_LARGE` before any database or question-bank work,
so one `ref-tests:create` holder cannot tie up the API or the external IHF service with a single
oversized batch.

### Participant groups

Staff share one library. Assign `participant-groups:view` and, for managers, `participant-groups:edit`
through Auth0 API permissions or the Keycloak client roles synchronized by the application.
Check the live grants before enabling the [group controls](FEATURE-TOGGLES.md#participant-groups).
`participant-groups:*` grants both. Existing explicit superadmin access applies. Exam, settings,
template, audit and score grants on their own confer no group access.

For Auth0, check that the configured API audience exposes both permissions and
assign them through designated staff roles. For Keycloak, map the corresponding
client roles on the configured API resource client and check composite roles
and inherited group mappings. Synchronization registers permissions without
assigning staff. Verify effective access in fresh sessions and after revocation.

- A **group manager** needs both group grants. Edit alone fails. No exam grant is needed.
- A **standalone organizer** needs group view and `ref-tests:create`.
- A **session organizer** also needs `ref-tests:create-exam-session`. The
  [browser route](#route-guards) additionally requires `ref-tests:view-list`
  and `ref-tests:view-exam-session`.
- A **settings operator** uses [settings grants](#assigning-settings-permissions)
  to manage availability. A privacy contact needs separately authorized help
  from the relevant managers to act on [individual records](PRIVACY.md#staff-assisted-requests-correction-erasure-and-export-support).

| Operations | Required live permissions | Purpose and controls |
|---|---|---|
| `participantGroups`, `participantGroupMembers` | `participant-groups:view` and the purpose rules below | Private list or selected group at the expected revision. Maximum 50 rows per page. |
| `createParticipantGroup`, `renameParticipantGroup`, `retireParticipantGroup` | `participant-groups:view` and `participant-groups:edit` | Management enabled. Names are organizational labels. Retirement erases the name and memberships. |
| `addParticipantGroupMember`, `correctParticipantGroupMember`, `renewParticipantGroupMember`, `removeParticipantGroupMember` | `participant-groups:view` and `participant-groups:edit` | Management enabled. Require storage authorization for addition, correction and renewal. |

Both reads check the purpose before access and again before returning names, counts, contact
details, confirmation dates, expiry dates or identifiers. `MAINTENANCE` requires edit and
`Features:ManageParticipantGroups`. `STANDALONE` and `SESSION` require
`Features:ImportParticipantGroups`, `ref-tests:create` and their live creation switch.
Staff without live `ref-tests:approve` need `Features:SubmitForApproval`.
Group queries do not expose scores, consent or exam records. Both default to
20 rows per page. Search accepts a group name of up to 100 characters. There is
no public directory, lookup by member email or navigation from a member to exams.

Submit one maintenance command at a time. Existing groups require the expected group revision
and changes to individual members require their member revision too. Responses only return a group
reference and revision or a safe error code. After an unknown outcome refresh before deciding
whether to act again. Only non-contact change metadata enters the group audit stream.
See [privacy, correction and removal](PRIVACY.md#reusable-participant-groups).

Only `createRefTests` and `createExamSession` accept an optional `groupRoster`. Its presence
requires live picker access to the actual destination. Standalone bindings use the original
zero-based input index. Session bindings use the submitted row key. The server checks group
and member revisions, expiry and the entire roster including manual rows before selecting
questions. It checks access again before persistence and checks the sources in the same
serializable transaction as the first exam write. Selecting contacts never updates membership.
The independent exam holds the confirmed details, including any local corrections. The
application cannot detect information retyped by hand into an ordinary manual request.

The `ROSTER_REVIEW_REQUIRED` error can report conflict codes and submitted positions only.
Use `inputIndex` for row-specific standalone failures. The source selection never enters
session receipts, invitations, audit details or retry records. A lost session response can be
reconciled by the authorized creator with the same request ID and row keys even after group
retirement. Never automatically repeat a standalone submission with an unknown outcome.
Adding entries and retrying an existing commitment cannot read the group library.

The [picker](PARTICIPANT-GROUPS.md#prepare-a-new-roster) limits each preview
separately. A final submission can span multiple previews. Use at most one
binding per row and 200 overall. Distinct-person acknowledgements bind the
specific conflict type, row set and values. The client keeps contacts and
bindings in memory, outside URLs and persistent storage. Private group requests
and creation with group selections bypass the client cache and automatic retries.
Do not capture variables, responses or request bodies in logs or analytics.

### Shared RefTest templates

The staff library is shared across both creators and starts disabled. Every
operation requires a signed-in staff subject, live `ref-tests:create`,
`Features:Templates` and an available creation destination. Sessions also require
live `ref-tests:create-exam-session`. The session creation screen additionally
checks `ref-tests:view-list` and `ref-tests:view-exam-session`. The usual
approval requirement applies.

| Additional live grants | GraphQL operations | Purpose |
|---|---|---|
| `templates:view` | `refTestTemplates`, `previewRefTestTemplate` | Browse active names and review permitted values for the destination |
| `templates:view` and `templates:edit` | `createRefTestTemplate`, `updateRefTestTemplate`, `retireRefTestTemplate` | Manage the shared library using versioned edits and retirement |

Synchronize both concrete permissions through the existing Auth0 or Keycloak
workflow. Assign them to the intended staff roles. The `templates:*` wildcard
covers both. Neither `ref-tests:*` nor settings administration alone grants
library access. Participant tokens have no access.

The preview omits protected choices. Fixed numbers and their availability need
`questions:view`, `ChooseQuestions` and `LookupQuestions`. Explicit scoring and
publication need the corresponding live `ref-tests:configure-scoring` and
`ref-tests:configure-publication` grants and their feature switches. Replacing a
template requires access to both its current and proposed choices. Retirement
requires management access even when the configuration cannot be read.
Reads and writes are private and marked `no-store`. Changes record the staff
actor, template ID, revision and categories of changed fields. Keep personal
information out of shared names. Applying a copy confers no permissions.
See the [operation contracts and audit events](REFTEST-TEMPLATES.md#graphql-and-audit)
and [rollout checks](DEPLOYMENT.md#shared-template-rollout).

### Private mailbox verification

| Permission | Operations | Authorization |
|---|---|---|
| `privacy:review-mailbox` | `previewMailboxReview`, `applyMailboxReview` | Exact staff claim and fresh live grant, valid bound staff browser session, POST only |

Assign this permission only to the designated privacy owner and authorized deputy.
The registration sync creates no assignments. Check effective Auth0 permissions or
Keycloak client roles and composite membership before enabling access. Verify that
`superadmin`, `privacy:*`, settings and ordinary group grants alone are denied.
Participants continue using the public privacy routes and individual exam credentials.

The two mutations operate on one exact address at a time. Never include a mailbox
in the URL or in an inline GraphQL literal. Use the private variable-based transport.
A five-minute protected preview binds the action, staff identity, sign-in and current
source revisions. Applying a change checks the grant again. A new review is required
after a version conflict, lost response or permission outage. The input must attest
to private documentation. Clearance also requires explicit resolution of the underlying
ambiguity, no pending interruption and no current conflict. The audit records the
reviewer, time and action on a random stream. Evidence stays in the restricted register.

[Private handling](PRIVACY.md) remains mandatory during feature pauses. A disputed
or shared mailbox cannot authorize combined export or erasure. A direct, verified
exam credential can authorize its own exam only. Clearing a requirement never
reactivates a retired link or an interrupted job.

The staff page at `/mailbox-review` never offers a directory or returns a recipient.
Both operations require a single input variable and a current staff cookie binding.
An explicit live denial withdraws this action locally even if the cached permission
list has yet to catch up. The server independently checks every decision. The client
does not retry, cache or report errors for either operation. After an uncertain outcome
the reviewer checks the private record and requests a fresh preview.

The lookup is derived from the normalized address. Treat it as personal data.
Do not place it in logs, general audit details, public responses, future subscriptions
or the private register. Use the [cutover and recovery procedure](DEPLOYMENT.md#shared-mailbox-verification-cutover)
before connecting an upgraded or restored instance.

### Application settings

| Permission | Operations | Authorization |
|---|---|---|
| `settings:view` | `applicationSettings` | Live read of the approved catalog and aggregate host status |
| `settings:edit` | `previewApplicationSettings`, `applyApplicationSettings` | Both live `settings:view` and `settings:edit` required |
| `settings:*` | All three settings operations | Settings namespace wildcard |

Register the two individual permissions on the Auth0 API or as Keycloak client roles on the
configured API audience. Assign only view to readers and both grants to editors. Superadmin
retains access. RefTest permissions and participant credentials grant no settings access.
If the identity provider cannot verify a grant, the request fails closed.

A five-minute protected confirmation binds the authenticated issuer and subject, revision,
inherited settings, locks, expected roles and reviewed operations. Saving repeats the live
checks and rejects a stale or altered confirmation. The server audits committed changes as
`ApplicationSettingsChanged` in the same transaction. The audit log retains its own permission.
The schema exposes typed values only for approved settings. Credentials, recipients, connection
details and other protected deployment values stay outside the API, client and audit payload.
Settings responses use private, no-store caching. Treat confirmation material as transient.
Use the [application settings guide](APPLICATION-SETTINGS.md) to review key ownership,
deployment locks, activation times and recovery without exposing provider values.

The [feature controls](FEATURE-TOGGLES.md) use the same live settings policies.
Only settings readers can inspect configured values, dependencies, effective availability
and aggregate queue estimates. Editors review the impact of a change, including actions
that become available indirectly. A changing queue count does not invalidate a review.
Host compatibility, the current revision, the proposed changes and their consequences
are checked again at save time. Neither wildcard permissions nor `superadmin` bypass
a disabled action. The settings editor itself remains reachable for recovery.

The [activation boundaries](FEATURE-TOGGLES.md#when-a-change-takes-effect)
apply to direct requests, nested choices and batches. Check the current staff grant
and target scope before returning a feature refusal. The browser only controls local
tools such as paste and column preferences. It cannot certify where submitted data
came from. Enforce all resulting lookups, selection rules and batch limits on the server.

**Mail integrity.** Results use the existing delivery intent. Other optional mail
uses opaque recipient slots bound to one job. Each slot contains a keyed digest
of a normalized address. The matching key is random per job and protected by
the [shared key ring](#data-protection-key-ring). Keep receipts, keys, payloads and
provider evidence restricted. A recipient can leave the original set on retry.
An added recipient cannot join it. Privacy erasure removes linked bindings and
receipts. A missing key, ambiguous response or abandoned reservation must block
automatic replay. Follow [delivery recovery](FEATURE-TOGGLES.md#resolve-a-partial-or-uncertain-send).

### Questions

| Permission         | Protects                                        | Type     |
| ------------------ | ----------------------------------------------- | -------- |
| `questions:search` | `searchQuestionsByNumber` query                 | Query    |
| `questions:view`   | `questionsByNumber` query                       | Query    |
| `questions:*`      | Wildcard — grants all `questions:*` permissions | Wildcard |

### Audit Logs

| Permission        | Protects                                    | Type     |
| ----------------- | ------------------------------------------- | -------- |
| `audit-logs:view` | `auditLogs` query (paginated, with filters) | Query    |
| `audit-logs:*`    | Wildcard — grants all `audit-logs:*` perms  | Wildcard |

Restrict [operational diagnostics](OPERATIONAL-DIAGNOSTICS.md) to authorized operators
through deployment access controls. Application roles and audit permissions grant no
access to host logs. A server-generated reference groups events within one operation.
Keep references private and use the original job, receipt and audit records in the
restricted systems to verify what happened. A diagnostic code or reference cannot
authorize a retry, release a hold or establish delivery.

## GraphQL Request Limits

The endpoint is reachable anonymously for the participant flow, so it enforces limits independent of
authorization (see `GraphQlLimitsConfiguration` in [CONFIGURATION.md](CONFIGURATION.md)): analysed
field and type cost limits, a maximum selection depth (`MaxExecutionDepth`, default 15, introspection
fields excluded), and a per-address rate limit. Schema introspection is disabled outside Development
unless `AllowIntrospection` is set, so anonymous clients cannot enumerate the administrator schema.

## Public Operations

These GraphQL operations intentionally have no `[Authorize]` policy or permission constant. Each is
listed with the control that replaces authorization. Any new public operation must be added here.

| Operation                    | Type         | Control                                                                                                 |
| ---------------------------- | ------------ | ------------------------------------------------------------------------------------------------------- |
| `refTestByToken`             | Query        | Participant credential, own schedule and state before start, own released content after completion |
| `createRefTestSession`       | Mutation     | Participant credential and current confirmation for a pending attempt (see [The Participant Invitation Token](#the-participant-invitation-token)) |
| `acceptPrivacyNotice`        | Mutation     | Participant credential, matching attempt and published offer, existing release checks on the returned attempt |
| `startRefTest`               | Mutation     | Participant credential and approval. First start also requires the current notice receipt and an open server-side start window. |
| `saveRefTestProgress`        | Mutation     | Participant credential; status and deadline re-checked                                                  |
| `completeRefTest`            | Mutation     | Participant credential, status and deadline checks, response restricted to released content |
| `withdrawConsent`            | Mutation     | Participant credential                                                                                  |
| `refTestTimeExtended`        | Subscription | Participant credential                                                                                  |
| `refTestSessionLock`         | Subscription | Participant session credential, revalidated every 30 seconds                                            |
| `requestPersonalDataExport`, `confirmPersonalDataExport` | Mutation | Email challenge and rate limits (see below)                                         |
| `requestPrivacyWithdrawal`, `confirmPrivacyWithdrawal`   | Mutation | Email challenge and rate limits (see below)                                         |
| `privacyNotice`              | Query        | Public, one published translation. No participant credential or staff identity required. |
| `enabledLanguages`, `scoreConfiguration`, `resultsEmailDelayMinutes`, `identityProvider` | Query | None — non-sensitive UI configuration |

All public operations are subject to the [GraphQL request limits](#graphql-request-limits).

## Public Personal-Data Export Verification

The `requestPersonalDataExport` and `confirmPersonalDataExport` mutations are intentionally public,
like the existing participant lifecycle mutations; they have no `[Authorize]` policy and require no
account or Auth0 permission. The confirmation key proves control of the mailbox before an export is
queued.

The request mutation returns the same acknowledgement for matching and nonmatching addresses.
An address must match a stored group membership or non-anonymized RefTest exactly after
normalization. A database collation match alone never qualifies. Eligibility, challenge persistence
and ID-only job enqueue share a serializable transaction. Issuance, challenge dispatch,
confirmation, document assembly and final PDF handoff check for known sharing, a dispute,
conflicting records or incomplete identity. Discovery retires previous challenges and
stops pending mail. A provider may already have accepted a message before discovery.
A retired verification link cannot release an export.
The delivery worker checks the request, member and group revisions, expiry status and permitted
exam and audit fields again before handing over the message. An ambiguous verified delivery
is flagged for [staff follow-up](PRIVACY.md#staff-assisted-requests-correction-erasure-and-export-support)
and the address is cleared. These protections remain active when group controls are disabled.
The request and confirmation operations have separate per-client-address rate
limits; their permit counts, window, and cleanup interval are configured under
`PrivacyChallengeConfiguration`. Export and withdrawal verification keys expire after 24 hours by
default; deployments may set `PrivacyChallengeKeyLifetimeHours` from 1 through 168.
The process-local backend is safe only for a single API instance. For a split API/Worker deployment
or API scale-out, set provider-neutral `State:Mode=Shared`, configure authenticated TLS Redis, select
the Redis rate-limit backend, and provide an HMAC secret. Worker-published Hot Chocolate events,
participant session locks, and privacy challenge limits then use the same shared Redis connection.
Redis keys contain only a service/environment/operation namespace and an HMAC of the normalized
trusted client address. Missing/unknown addresses and Redis failures deny the operation. A request
still returns its generic acknowledgement without processing when the limiter is unavailable.
Confirmations are denied without processing. These failures do not affect unrelated API operations.
Proxy trust and actual client-IP resolution must be validated before rollout; forwarded headers are
not trusted from arbitrary peers.

The email link is `/privacy/export-confirmation?lang=<locale>#<key>`. The initial page load must
only display the confirmation page: the client reads the key from the fragment, removes it from
the address bar/history, and sends it to `confirmPersonalDataExport` only after the participant
explicitly clicks Confirm. The server stores a hash for one-time atomic consumption and keeps only
a data-protected transient copy while retrying email delivery. The job carries the request ID only;
the raw key is not persisted in job or audit data.

### Export follow-up

A verified export can proceed while publication is pending. The PDF explains
withheld sections and includes a grade only after score release. The worker limits
audit history to permitted fields, including for legacy, nested and free-form
content. It leaves the staff audit trail intact. Release adds no new export
categories. After rendering, the worker rechecks the verified recipient, consent,
completion and allowed content before handing off the document.

When material is withheld the request audit records
`PersonalDataExportFollowUpRequired` with a nonpersonal flag. The designated
privacy contact reviews flagged requests through the [staff-assisted process](PRIVACY.md#staff-assisted-requests-correction-erasure-and-export-support),
checks delivery and remaining holds, and records the outcome in the case file.
For an updated copy after release, the participant submits a new request at
`/privacy/export-request` and confirms the fresh mailbox challenge. There is no automatic
resend, alternate recipient or staff bypass.

An export provider timeout, HTTP 408 or 5xx response after handoff can leave delivery
uncertain. Reconcile this privately before sending anything else. A definite rejection
can follow the bounded retry rules while the request remains eligible. Future expanded
or portable exports (#947 and #950) must repeat the mailbox and publication checks at
selection, rendering and handoff, including on retry. Eligibility for each format
requires its own decision.

## Public Consent-Withdrawal Verification

The `requestPrivacyWithdrawal` and `confirmPrivacyWithdrawal` fields are public GraphQL mutations.
Participants need no account or Auth0 permission. A one-time challenge verifies control
of the mailbox. It authorizes automatic processing only while the mailbox remains
uncontested and eligible.

`requestPrivacyWithdrawal` returns a payload containing only
`privacyWithdrawalRequestAcknowledgement.acknowledged: true`, including for unmatched, duplicate,
invalid, or rate-limited email requests. Its generated input wrapper contains a nested `input`
object with the email. A retained membership alone can qualify, as can a
non-anonymized RefTest or a live failed-entry retry. The response never identifies
which records match. Conflicting names or incomplete identity details among matching
memberships and exams require [staff verification](PRIVACY.md#staff-assisted-requests-correction-erasure-and-export-support).
A known dispute or sharing requirement persists after one record disappears.
The service rechecks at challenge dispatch, confirmation and in the final erasure transaction.
When verification first uncovers ambiguity, it consumes the valid key, returns false,
preserves the private request and leaves the participant records untouched.
A held mailbox target cannot resume automatically. The direct credential for an individual
exam can authorize only that target. Unresolved legacy claims stay on the private path.

The confirmation input wrapper carries the one-time key.
`confirmPrivacyWithdrawal` returns a payload containing only
`privacyWithdrawalConfirmationResult.accepted`. It is true only after the withdrawal service
validates and consumes the unexpired one-time key and commits the confirmation and any required
durable processing work. Invalid, expired, replayed or rate-limited attempts return false.
Confirmation removes matching memberships and handles retry data immediately.
Only eligible RefTests require queued anonymization. An accepted response alone
cannot establish that processing finished. The public acknowledgements contain
only their generic `acknowledged` and `accepted` values. Withdrawal service logs omit participant
email addresses, raw keys, and RefTest identifiers; they use fixed failure messages and aggregate
retry counts. Request/challenge and batch audit events record lifecycle details and aggregate
counts, not participant addresses, raw keys, or individual RefTest identifiers. Challenge-email
jobs carry only a challenge ID, and batch jobs only a batch ID; RefTest IDs remain in durable target
rows, not job payloads. Separately, each erasure records a `RefTestAnonymizedEvent` on that
RefTest's own audit stream, keyed by its RefTest ID, as per-record erasure evidence.

Request and confirmation attempts use separate per-client-address fixed-window rate limits, shared
with the corresponding public export operations. Defaults are five requests and ten confirmation
attempts per 60-second window. Configure the window and permit counts under
`PrivacyChallengeConfiguration` (`RateLimitWindowSeconds`, `RequestRateLimitPermitLimit`, and
`ConfirmationRateLimitPermitLimit`).

Confirmation is available only as a GraphQL mutation, not a query. A GET request cannot consume a
key. The key is consumed once by the server and is never returned by either mutation.

---

## Wildcard & Superadmin Resolution

The `TaskPermissionHandler` resolves permissions in the following order:

1. **Superadmin** covers all ordinary permission checks. For `privacy:review-mailbox`, only an exact canonical grant qualifies and neither shortcut applies.
2. **Exact match**: `ref-tests:create` matches only `ref-tests:create`
3. **Namespace wildcard**: `ref-tests:*` matches any `ref-tests:…` permission

For OR-semantics (a field accessible with any one of several permissions), the `AnyTaskPermissionHandler` applies the same resolution logic against a set of permissions and succeeds on the first match.

---

## Suggested Roles

| Role       | Permissions                                                                                                                                                        |
| ---------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| `Admin`    | `ref-tests:*`, `questions:*`, `audit-logs:*`                                                                                                                       |
| `Auditor`  | `audit-logs:view`                                                                                                                                                  |
| `Approver` | `ref-tests:view-list`, `ref-tests:view-detail`, `ref-tests:approve`                                                                                                |
| `Creator`  | `ref-tests:create`, `ref-tests:view-list`, `ref-tests:view-detail`, `ref-tests:view-detail-questions`, `ref-tests:view-titles`                                     |
| `Manager`  | `ref-tests:view-list`, `ref-tests:view-detail`, `ref-tests:view-detail-questions`, `ref-tests:send-invitations`, `ref-tests:send-results`, `ref-tests:send-report` |
| `Viewer`   | `ref-tests:view-list`, `ref-tests:view-detail`                                                                                                                     |

### Assigning settings permissions

| Provider | Viewer | Editor |
| --- | --- | --- |
| Auth0 | Assign `settings:view` on the configured API through a staff role. | Assign both `settings:view` and `settings:edit` on that API. |
| Keycloak | Map the `settings:view` client role on the configured API audience. | Map both `settings:view` and `settings:edit` client roles on that audience. |

Verify the two individual permissions after synchronization. Check inherited group,
composite, `settings:*` and `superadmin` grants before opening access. The suggested
Admin role above has no implicit settings access. An edit-only assignment cannot
read, preview or apply changes. Test each role with a fresh session and confirm
that removing edit after preview blocks the save. Keep audit access separate.

### Assigning publication permissions

Example additions to existing roles for [publishing results](../README.md#publishing-results)
are shown below. Check inherited groups, composite roles, `ref-tests:*` and
`superadmin` before assigning an Auth0 API permission or Keycloak resource-client
role. Verify effective access after a fresh sign-in and after revocation.

| Task | Example assignment |
| --- | --- |
| Use the defaults | Keep the existing creation grants, including `ref-tests:create-exam-session` for a sitting. |
| Choose custom rules | Add `ref-tests:configure-publication` to an authorized creator. |
| Preview and release a standalone manual score | Grant `ref-tests:view-detail` and `ref-tests:publish-results`. |
| Release session scores | Also grant `ref-tests:view-list` and `ref-tests:view-exam-session`. Add `ref-tests:view-exam-sessions` for directory navigation. |
| Include answers, even implicitly | Add `ref-tests:view-detail-questions` to the applicable release grants. |
| Send existing results or reports | Grant `ref-tests:send-results` or `ref-tests:send-report` independently. |

### Assigning scoring permissions

The suggested `Creator` role uses deployment defaults. To let selected creators change
rules, grant `ref-tests:configure-scoring` separately. Startup sync registers the
permission for assignment. It does not choose recipients. Check inherited roles first.
Anyone holding `ref-tests:*` or `superadmin` already has this capability. Removing a
direct grant leaves access intact if either broader grant still applies.

- **Auth0.** Verify that the API identified by `Identity:Auth0:Audience` exposes
  `ref-tests:configure-scoring`. Add it to a dedicated role on that API and assign
  the role to the intended creators using the [Auth0 setup](#auth0-setup).
- **Keycloak.** Verify the same client role on the resource client identified by
  `Identity:Keycloak:Audience`. Map it to the intended users or a designated staff
  group. Check ancestor groups and composite roles for inherited access.

Verify effective grants after signing in again. A default-only creator should see
read-only rules. An authorized creator can customize them. Test both with and without
`ref-tests:approve`. Keep session creation, result access and answer access separate.

### Assigning scheduling permissions

For [scheduling](../README.md#scheduling-an-exam), choose the smallest applicable set below.
These are suggested assignments of [existing permissions](#reftests). Check wildcard roles
and inherited access when rolling out new grants.

| Staff task | Required grants for the workflow |
| --- | --- |
| Find and reschedule a sitting from the directory | `ref-tests:view-list`, `ref-tests:view-exam-sessions`, `ref-tests:view-exam-session`, `ref-tests:reschedule-exam-session` |
| Reschedule a standalone or eligible individual attempt from its detail page | `ref-tests:view-detail`, `ref-tests:reschedule` |
| Replace a closed window on an individual reset or revival | Individual edit grants plus `ref-tests:reset` or `ref-tests:revive` for the requested action |

Keep approval and manual delivery separate. Verify that a creator without either edit grant
cannot reschedule, that a revoked grant prevents confirmation and that a session editor
cannot change a single attempt without the individual grant. Check [legacy deadlines](CONFIGURATION.md#reftestexpirationconfiguration)
and [invitation data handling](PRIVACY.md#exam-schedules-and-invitations) before enabling dispatch.

---

## Backend Implementation

The `RefTestManagement.Security` project (no dependencies on other projects) contains:

| Type                              | Purpose                                                          |
| --------------------------------- | ---------------------------------------------------------------- |
| `Permissions`                     | Single source of truth for all permission string constants       |
| `TaskPermissionRequirement`       | `IAuthorizationRequirement` for a single required permission     |
| `TaskPermissionHandler`           | Handles exact match, wildcard, and superadmin bypass             |
| `AnyTaskPermissionRequirement`    | Requirement satisfied by any one of N permissions (OR semantics) |
| `AnyTaskPermissionHandler`        | Handler for OR-permission requirements                           |
| `TaskAuthorizationPolicyProvider` | Resolves `anyof:perm1\|perm2` policy names at runtime            |
| `SecurityServiceExtensions`       | `AddTaskBasedAuthorization()` — registers all of the above       |

Registered in `Program.cs`:

```csharp
services.AddSecurityConfiguration(configuration); // Auth0 OIDC + JWT Bearer
services.AddTaskBasedAuthorization();             // task-based permission policies
```

`RefTestManagement.Api/Identity/SecurityStartup.cs` refreshes the principal's `permissions` claims from the current effective Management API grants during OIDC/JWT validation and cookie validation. Cookie claims are renewed when the grant set changes.

## Permission freshness and failure behavior

The API resolves direct user grants and permissions inherited through assigned roles, filtered to
the configured API audience. Each API process caches a user's successful snapshot for four minutes
and shares one in-flight refresh per user; an internal limit of four concurrent refreshes per
process bounds work without asserting an Auth0 tenant quota.

Permission grants are changed outside this application, and the application has no permission-change
event callback. Revocation is therefore handled in two layers:

- **Policies marked `live:` check the identity provider at call time.** Policies that use the
  `live:` prefix (every GraphQL mutation that changes RefTest, approval, deletion, email, reset, or
  update state) first consult the cached snapshot. If the cache denies the permission, the request is
  denied without a live lookup for that permission. For each required grant that passes the
  cache check, the API checks the Management API (Auth0) or Admin API (Keycloak) directly.
  `Identity:LivePermissionTimeoutSeconds` (default `2`) applies to each check. A revoked
  required grant, timeout, provider error or missing subject denies the operation. This
  applies to exam creation defaults, publication defaults, protected publication fields,
  previews and all three [settings operations](#application-settings) too. A separate
  check controls whether a standalone or session creation command can skip approval. If that check fails,
  accepted attempts require approval.
- **Other reads and UI visibility use the cache.** Non-live queries and the `/Account/Permissions` snapshot use the
  cached snapshot. A revocation there is observed at the next authentication validation after the
  cached snapshot expires, with a maximum four-minute snapshot age per API process. The UI can still
  show a control for up to that long; the mutation check above is what enforces it.

Permissions are also refreshed without the cache at sign-in and when the session's tokens are
refreshed, so a user who signs in again gets current grants immediately.

When a snapshot expires, a Management API 429, outage, or other refresh failure never falls back to
the cached grants. Cookie and bearer authentication fail closed if a fresh snapshot is unavailable.
When an authenticated request reaches `/Account/Permissions` but no current snapshot is available,
the endpoint returns an empty-body `503 Service Unavailable` rather than a permission list; a
failure during authentication can deny the request before the controller runs. Staff verification
errors lock private UI until identity and access can be checked again. A confirmed loss of access
retires the affected work. Callers can request an immediate refresh after a role change.

**Staff action availability.** `GET /Account/Capabilities` requires authenticated staff,
just like `GET /Account/Permissions`. Participant invitation and session credentials grant
no access. The response is private and marked `no-store`. The API evaluates the current
permission snapshot, including namespace wildcards, against fresh installation settings.
If either snapshot is unavailable the action returns an empty-body 503. Keep optional
actions unavailable until a successful refresh. The existing permission endpoint and
access to protected recovery workflows remain independent of this read.

Omitting the version or requesting `?version=2` preserves the original response
with only `version`, `actions` and `reportFormats`. With `?version=3`, an eligible
creator with library access can also receive the `Templates` action. Editing
requires its own permission. A client reading a version 2 response must keep
templates unavailable. Version 4 adds `ManageParticipantGroups` and `ImportParticipantGroups`
for eligible staff. A client on an older version must keep both unavailable.
The current browser requests version 4. Only an unredirected empty 400 from
that unsupported-version request allows a single retry at version 3 for the
same viewer. A 401, 403, server error, malformed success or network failure
keeps optional actions closed. Never cache or reuse a previous user's response.
Action names describe the caller's available UI controls. Invitation and result requests
are distinct from dispatch. The format list can contain `PDF` and `XLSX` only when the
caller may request a report. The response omits administrative settings, deployment
sources, recipients, permission lists and queue details. These UI hints cannot authorize
an operation. Each operation still enforces its own grants, live checks, data scope,
exam state and feature restrictions.

**Token refresh.** Interactive sign-in stores the provider's refresh token in the encrypted
authentication cookie (`SaveTokens`, with the `offline_access` scope requested). When the access token
is within 60 seconds of expiry, the cookie validator exchanges the refresh token at the provider's token
endpoint (`OidcTokenRefresher`). Concurrent requests for the same session share one exchange, and a
successful result is reused for at most 60 seconds and never beyond its expiry. A rejected
credential requires fresh sign-in. A transient provider failure denies access without extending
the old ticket. Provider prerequisites are listed in [CONFIGURATION.md](CONFIGURATION.md#identity-permission-freshness).
Concurrent refreshes that land on different replicas are not coordinated; with rotating refresh tokens
a race can end a session, which the user recovers by signing in again.

**Optional staff reads.** Authorization still applies to every field. The server checks
`SuggestTitles` for `refTestTitles`, `SearchQuestions` for `searchQuestionsByNumber`,
`LookupQuestions` for `questionsByNumber` and `AuditBrowser` for `auditLogs` before
loading the requested data. Aliases, pagination and direct GraphQL documents have the
same checks. Disabled reads return `FEATURE_DISABLED`. A failed settings read gives
`SETTINGS_UNAVAILABLE`. Disabling the browser leaves audit recording and retention intact.

`StaffQuestionReview` protects staff `refTest.questions`, selected answers, wrong answer
and question IDs, and revealing question selections in session settings. Attached fields
return null or an empty list when unavailable, preserving the parent record, totals and
existing field authorization. The participant path uses its own token and publication rules.

### Staff browser sessions

Interactive sign-in issues an independent comparison value in the protected ticket and a
separate HttpOnly companion cookie. Both belong to one issuer and subject. A sliding renewal,
a token exchange or changed permissions preserve the sign-in. A second sign-in, even by the
same staff member, starts a new one. An old ticket cannot authenticate without its matching
companion. A late renewal can force a new login if it overwrites the active ticket.

- `GET /Account/Session` verifies the cookie pair and returns only version 1 and a comparison
  marker. Keep cookie-authenticated account calls and staff GraphQL on the same origin.
  Keep the marker in memory only.
  Never log or broadcast it. It cannot grant permissions or authenticate a caller on its own.
- Send one `X-RTM-Staff-Session` header for the verified sign-in on `GET /Account/User`,
  `GET /Account/Permissions`, `GET /Account/Capabilities`, `POST /Account/Logout` and every
  staff GraphQL request, including each server-sent event connection. Private responses
  and refusals use `private, no-store`. The legacy
  `GET /Account/IsAuthenticated` boolean cannot authorize any action.
- Without that header GraphQL ignores staff cookies before resolving the request. Public
  configuration, privacy challenges and participant links keep their own controls. Explicit
  bearer clients use the existing JWT verifier and grants. Mixed bearer and marker requests
  are refused. No operation name can bypass this decision.
- A 401 on a session check means the credentials are missing, incomplete, expired or
  rejected. A 409 at the binding check stops execution for conflicting credentials or
  a missing, repeated or mismatched comparison header. End the old view in either case.
  Start again from home under a verified sign-in. A 403 at the origin check calls for
  checking the deployment origin and proxy. A 503 during verification keeps private
  content locked. Retry verification after recovery without replaying the command.
- `POST /Account/Logout` uses the bound local ticket, even during a provider outage. It clears
  both cookies and returns a configured provider destination for top-level sign-out.
  A completed local logout does not establish that the identity provider has signed out.
  An already accepted sign-out arriving late may clear a newer cookie pair and require sign-in.
  GET cannot end a session. `GET /Account/Login` retains local redirect validation.

**Returning to a tab.** The app hides and locks staff content while checking the session.
Focus, visibility, reconnection and page restoration trigger checks. A same-origin
`BroadcastChannel` can request an earlier check with a fixed hint. The hint carries no
identity or authorization. A visible, online tab also schedules checks every 60 seconds.
Suspension, browser throttling and network delays can extend detection time. Changing a
cookie elsewhere cannot instantly erase a screen or revoke an already admitted request.

Every staff mutation, including previews and `sendReport`, requires a new check before
dispatch. The API compares the header with the authenticated sign-in before execution.
If interrupted before dispatch, review the unsent draft when access returns. If the
outcome is uncertain, check the saved record or receipt as the original authorized user
before deciding whether to retry. Never transfer an action to the replacement account.
See the [shared-browser rehearsal and cutover](DEPLOYMENT.md#staff-session-cutover).

The only API controller routes are the account actions (Login, Logout, User,
Session, IsAuthenticated, Permissions and Capabilities). There is no separate REST report or
download endpoint. The `sendReport` mutation requests mail. Classify any future download
route and enforce authorization, disclosure and feature checks on the server before adding it
to the route inventory in `FeatureReadTests`.

**Subscriptions.** Staff streams (`refTestUpdated`, `refTestsUpdated`) require the live
grant and `StaffLiveUpdates` at admission, before each event and every 30 seconds while
idle. Denial or unavailable controls close the stream before another payload can be sent.
Completion events also apply the staff review restrictions separately for each caller.
These controls leave participant time-extension and session-lock signals available.

---

## Frontend Implementation

### `PermissionsService`

`StaffSession` checks the sign-in and reads the matching profile and permissions together.
`PermissionsService` exposes the viewer's grants through `permissions` and
`hasPermission(permission)`. A locked editor can retain its previous viewer in memory.
Use the session's readiness and request lifetime for access to private work. On verified
loss, discard affected fields, drafts and selections. On retirement, stop watches,
timers and subscriptions, discard private cache entries and ignore late callbacks.
Keep participant and public operations independent.

```typescript
// Force a re-fetch after role changes (optional)
permissionsService.refresh();
```

### `HasPermission` Directive

Structural directive that conditionally renders elements based on a permission:

```html
<button *hasPermission="Permissions.RefTests.Create">Create</button>
```

### Route Guards

Declare protected routes with `staff()` in `app.routes.ts`. It supplies the guards and
the same access requirements to the mounted shell so a permission or capability change
can close a route that is already open.

```typescript
{
  path: 'ref-tests',
  ...staff({ permissions: [Permissions.RefTests.ViewList] }),
}
```

| Route               | Required permissions    |
| ------------------- | ----------------------- |
| `/ref-tests`        | `ref-tests:view-list`   |
| `/ref-tests/create` | `ref-tests:create` and `CreateStandalone` |
| `/ref-tests/:id`    | `ref-tests:view-detail` |
| `/ref-tests/:id/questions` | Detail access plus `ref-tests:view-detail-questions` and `StaffQuestionReview` |
| `/audit-logs` | `audit-logs:view` and `AuditBrowser` |
| `/settings` | `settings:view` to open, plus `settings:edit` to review and save changes |
| `/participant-groups` | `participant-groups:view`, `participant-groups:edit` and the `ManageParticipantGroups` capability |
| `/exam-sessions` | `ref-tests:view-list` and `ref-tests:view-exam-sessions` |
| `/exam-sessions/:id` | `ref-tests:view-list` and `ref-tests:view-exam-session` |
| `/exam-sessions/create` | Both session detail grants, `ref-tests:create`, `ref-tests:create-exam-session` and `CreateSessions` |

Creation in the UI opens the saved session, so it requires detail access in addition to
the [creation mutation's permissions](#reftests). Grant directory access separately to let
organizers browse sessions. For additions or retries, grant the corresponding command and
`ref-tests:create` alongside detail access. Check existing wildcard assignments when rolling
out new permissions. Session access applies across sittings, with no restriction to the creator.

The session page requests operational data by default. It uses a separate results query
only with `ref-tests:view-detail` or `ref-tests:view-detail-questions`. Opening the
individual RefTest page still requires `ref-tests:view-detail`. Neither the UI guard nor
the visibility of a button replaces the API checks.

### Cookie notice

The app uses the ASP.NET Core authentication cookie, the staff binding cookie and short-lived OIDC correlation and nonce cookies, all set by the API (see [PRIVACY.md](PRIVACY.md#cookies)). The Angular `CookieBanner` is notice-only: it links to `/cookies` and records acknowledgement in `localStorage` under `cookie-notice-acknowledged`. It does not gate any security-relevant behavior.

## The Participant Invitation Token

An **exam session ID** identifies a sitting for authorized staff. A roster entry ID identifies
one place in it. Neither grants access. An **invitation token** opens one participant's
RefTest. The **browser session credential** lets the participant continue that same test
after consent. Both participant credentials are private and neither grants roster access.
Share only the individual invitation with its intended participant. Never use a staff
session URL as a group invitation.

A participant opens their test through a link containing an invitation token. The token is the
initial credential: there is no sign-in on that flow, because participants are not Auth0 users.

Participant queries and lifecycle mutations return the dedicated `ParticipantRefTest` GraphQL
contract. The welcome response includes `serverTimeUtc`, `opensAtUtc`, `startBeforeUtc`,
`timeZoneId`, `maxTimeInMinutes` and `availability` for that attempt. These values come from the
server, including for previously delivered invitations. Invalid credentials, anonymized attempts,
pending approval and rejection yield the same lookup error without a schedule or roster details.
Submitting a withdrawal queues work. The worker invalidates both credentials when it anonymizes
the attempt.

An approved attempt is `WAITING` until opening and `READY` from opening up to the exclusive
start deadline. Neither status reveals question IDs, selections or scores. Selecting nested
questions returns an empty list without contacting the question bank, including when accepting
the privacy notice. A lookup that detects expiry before the worker runs returns the existing
`RefTestExpiredError` and requests expiration processing. An attempt already marked expired
reports `CLOSED`. Both states block a new start.

Only the server can start the timer. It checks the credential, current privacy notice acceptance,
approval and time window again at start. The first valid start and the roster lock commit together.
A competing write requires a fresh decision. A `RUNNING` attempt retains its original start time
even with no saved answers. Passing the start deadline never shortens the timer or an approved
extension. At the end of the timer the server stops returning questions and refuses resume.
The existing 60-second grace still accepts answers in flight and final submission.
Participant reads request answer correctness and question numbers only after review release.
The answer order stays stable across refreshes and result review.

A participant's `noticeOfferRevision` is the version of that attempt. `acceptPrivacyNotice`
checks the credential, `expectedAttemptId` from the participant's GraphQL `id`,
`noticeOfferRevision`, public `noticeRevision`, `noticeVersion` and `noticeLanguage`
captured with the choice. Staff grants, including `superadmin`, cannot replace the
participant credential. A pending confirmation returns a `noticeReceiptId` only in
that mutation's response.
It has no independent authority. Pending exchange checks current proof and first start must
also supply the exact winning receipt. A lost response can repeat the original choice without
creating another event. A changed offer or unavailable archive blocks new starts even with
optional features disabled. Resume and result access keep their existing controls.
An explicit `acknowledgeOnly` choice for a later edition needs an attributable start. It never
replaces that start's evidence or unlocks held data. Keep credentials, receipts, consultation
history and evidence out of URLs, diagnostic logs, notification payloads and shared caches.

The welcome screen passes the receipt in transient navigation info. The take screen
consumes it once and waits for the session lock. A reload cannot repeat the Start
action. A changed offer returns `PrivacyNoticeChangedError`. A missing or unreadable
current publication returns `PrivacyNoticeUnavailableError`. Release the lease on a
refusal and return to welcome without carrying the old choice forward. After an
uncertain start, use a fresh credential-bound read under the lease. A confirmed
running attempt resumes on its server timer. Never infer a new start from a timeout.
Pending clients missing the required choice or receipt must reload the current UI.

The public `privacyNotice` query reads one of `en`, `nl`, `fr` or `de` from the shared archive.
A request without arguments reads the current English edition. A public revision ID can
select a previous edition in the requested language. The response identifies superseded
text and links it to the current edition. The privacy page must keep assistance and rights
requests available even when the requested translation cannot load.

The query returns no content for an invalid, unavailable or future edition. It exposes
no draft, settings document, review digest, evidence, attempt or credential. Responses
are private and use `no-store`. The current publication must be resolved again before
a first start. Viewing a notice never creates evidence or grants access.

Use `/privacy?revision=<public-revision>&lang=<language>` for a specific edition.
The query's `revision` and `currentRevision` identify public documents only.
`serverTimeUtc` and `refreshAtUtc` help clients refresh at the Brussels calendar
boundary. The server independently verifies the current edition before committing
confirmation or first start. Restrict the deployment package and database access
for [offline publication](CONFIGURATION.md#publishing-a-privacy-notice) to authorized
operators. The command relies on deployment access controls. Application permissions
expose no publication mutation.
After a restore, [verify the approved edition](DEPLOYMENT.md#privacy-notice-cutover)
before allowing new starts.

After acceptance, the public `createRefTestSession` mutation exchanges an invitation for a
data-protected session credential. Possession of the participant credential authorizes the
operation. Repeated exchange of a browser credential keeps its original expiry. If that
credential expires, including while waiting for results, reopen the original valid invitation.
Only a start strictly before expiry can extend the credential through a running exam. Its
validity then covers at least one hour beyond the current deadline, including approved
extensions. Credentials issued during an exam are valid for at least 12 hours or until one hour
after the deadline, whichever is later. All session credentials are bound to the RefTest ID
and its current invitation-token digest, so token rotation and anonymization invalidate them.
Session-lock subscriptions revalidate credentials every 30 seconds and release their lock after
expiry or invalidation.

Putting a credential in a URL is a deliberate trade-off, made because requiring an account for a
one-off test would keep most participants from ever taking it. The risks that choice carries are
mitigated rather than ignored:

After acceptance or resuming, the UI exchanges the invitation token and replaces the URL with
`/ref-test/take`. Only the expiring session credential is kept in browser history state for reload
and resume. Invitation emails use `/ref-test?lang=<locale>#<invitation-token>`. The invitation
fragment is moved into history state while the UI redirects to the tokenless welcome route; tokens
are not accepted in the path.

| Risk                                       | Mitigation                                                                                                     |
| ------------------------------------------ | -------------------------------------------------------------------------------------------------------------- |
| Token leaks through the `Referer` header   | New invitation tokens are in the URL fragment, which browsers do not send in HTTP requests or `Referer` headers; the API also sends `Referrer-Policy: no-referrer`. |
| Token guessed                              | Tokens are 32 lowercase hex characters from `RandomNumberGenerator`, not `Guid.NewGuid()` — 128 bits of cryptographic randomness. |
| Token exposed from database rows           | `RefTests.Token` stores a SHA-256 digest; a data-protected retry copy is cleared after delivery, token rotation, or anonymization, and queued invitation jobs contain only the digest. |
| Session token replayed after rotation or expiry | The protected session token is bound to the current invitation digest and validated against the active test deadline; participant lookups and live session locks revalidate it. |
| Token replayed after the test is over      | Every participant mutation re-checks status, and the server enforces the deadline independently of status.       |
| Token reused after a problem               | Operators can regenerate a token, which invalidates the previous link.                                           |
| Oversized or malformed token in a lookup   | Only 32 lowercase hex characters are accepted before hashing; the stored digest cannot be submitted as a credential. |

Residual risk that is accepted: server access logs may retain tokens from invitation links issued in
any path-based format, and the path format is not routed. Invitation links use a fragment, but after the UI reads it the invitation token is temporarily kept in browser
history state until the session exchange; same-origin scripts can read it. The session credential
remains in browser history state on tokenless routes, and anyone who can read a still-valid
credential can resume that one participant's test. Credential expiration and binding limit this
exposure. A mailbox correction, operator rotation or anonymization invalidates prior access.
The invitation and its exchanged credentials compete for the same participant lease.
Renewed access uses a separate lease immediately, even while the old connection
awaits its next check. Timer streams recheck current access before each event.
A late disconnect cannot release a replacement invitation's lease. Drain old
lock streams during the [coordinated cutover](DEPLOYMENT.md#recipient-correction-cutover).

## Response Security Headers

The API emits these headers on responses, including the SPA; HSTS is sent only for HTTPS outside
Development:

| Header                       | Value                                                  | Why                                                                     |
| ---------------------------- | ------------------------------------------------------ | ----------------------------------------------------------------------- |
| `Content-Security-Policy`    | See directives below                                   | Restricts resource sources, limits inline allowances to styles, and blocks objects and frames. |
| `Referrer-Policy`            | `no-referrer`                                           | Prevents this page's URL from being sent as a referrer.                 |
| `Strict-Transport-Security` | `max-age=31536000` (one year; non-Development HTTPS only) | Requires HTTPS on later visits after a successful HTTPS response.   |
| `X-Content-Type-Options`    | `nosniff`                                               | Stops content-type sniffing.                                             |
| `X-Frame-Options`           | `DENY`                                                  | Blocks framing, so the test cannot be clickjacked.                       |

The API's Content-Security-Policy response header has these directives (shown one per line):

```text
default-src 'self';
script-src 'self';
worker-src 'self' blob:;
style-src 'self';
style-src-elem 'self' 'unsafe-inline';
style-src-attr 'unsafe-inline';
connect-src 'self';
img-src 'self' data:;
font-src 'self' data:;
object-src 'none';
frame-src 'none';
base-uri 'self';
form-action 'self';
```

Angular injects component styles into runtime-created `<style>` elements and the UI uses dynamic
style attributes for progress and time-picker positioning. The Angular service worker verifies
`/index.html` against its precache hash, so injecting a per-response nonce into that file would
change its bytes and break service-worker installation or updates. The API therefore serves the
index unchanged and limits inline allowances to styles; scripts remain same-origin only, and
objects and frames remain blocked. A stricter style-element policy requires a service-worker-safe
nonce or generated-hash design. Production builds disable Angular's `inlineCritical` optimization,
keeping critical CSS and its media-switch script out of the HTML; the stylesheet remains a
same-origin external asset. HSTS is added by ASP.NET Core's HSTS middleware for HTTPS responses
outside Development, with a one-year max-age and no subdomain scope.

`index.html` has best-effort meta fallbacks for `Referrer-Policy` and `X-Content-Type-Options`,
but CSP is intentionally response-header-only to avoid duplicate policies. Browsers ignore
`X-Frame-Options` and `X-Content-Type-Options` in markup, and a meta `Referrer-Policy` applies
only from the point the parser reaches it. The response headers are authoritative.
