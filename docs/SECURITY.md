# Security & Permissions

This document describes the task-based permission system used by the RefTest Management Platform.

## Overview

The application uses **Auth0** or **Keycloak** for authentication (selected by `Identity:Provider`) and a **task-based permission system** for authorization. Every protected GraphQL operation maps 1:1 to a named permission. Effective permissions are refreshed from the active provider (Auth0 Management API, or Keycloak client roles on `reftest-api`; see [KEYCLOAK.md](KEYCLOAK.md)) and supplied to authorization as `permissions` claims.

The backend enforcement lives in the `RefTestManagement.Security` class library. The Angular frontend uses a `PermissionsService` and a `HasPermission` structural directive for reactive, signal-based UI control.

## Audit records and privacy redaction

Meaningful RefTest changes are recorded as append-oriented audit events. The event stream is not
strictly immutable: privacy erasure and retention cleanup replace known personal-data values in
event payloads with `***`. Erasure also replaces the actor name/email on participant-attributed
events; retention cleanup redacts actor name/email on expired rows and archives them instead of
deleting them. Event type, time, and other non-sensitive accountability details remain.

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
`reftest-api` client, with the same name as the permission (for example `ref-tests:view-list`).
Users receive permissions through direct client role mappings, through group client role mappings
(including the roles of ancestor groups), or through composite roles. The API reads these from the
Keycloak Admin API, expands composite roles transitively, and treats a disabled or missing user as
unauthorized.

---

## Permission Reference

### Special Permissions

| Permission   | Description                                                                    |
| ------------ | ------------------------------------------------------------------------------ |
| `superadmin` | Bypasses all permission checks — grants unrestricted access to every operation |

### RefTests

| Permission                        | Protects                                          | Type     |
| --------------------------------- | ------------------------------------------------- | -------- |
| `ref-tests:create`                | `createRefTests` mutation                         | Mutation |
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
| `ref-tests:approve`               | `approveRefTests` / `rejectRefTests` mutations    | Mutation |
| `ref-tests:send-invitations`      | `sendRefTestInvitations` mutation                 | Mutation |
| `ref-tests:send-results`          | `sendRefTestResults` mutation                     | Mutation |
| `ref-tests:send-report`           | `sendRefTestReport` mutation                      | Mutation |
| `ref-tests:view-list`             | `refTests` query + `refTestsUpdated` subscription | Query    |
| `ref-tests:view-exam-sessions`    | `examSessions` query, also requires `ref-tests:view-list` | Query |
| `ref-tests:view-exam-session`     | `examSession` query, also requires `ref-tests:view-list` | Query |
| `ref-tests:view-detail`           | `refTest` query + `refTestUpdated` subscription   | Query    |
| `ref-tests:view-detail-questions` | `questions` field on `RefTest` (detail page)      | Query    |
| `ref-tests:view-titles`           | `refTestTitles` query                             | Query    |
| `ref-tests:*`                     | Wildcard — grants all `ref-tests:*` permissions   | Wildcard |

**Exam session commands.** Each mutation requires its own permission and `ref-tests:create`.
Adding or retrying entries also requires both `ref-tests:view-exam-session` and
`ref-tests:view-list`. Each required grant must pass the cached and live checks on every
submission, including a replay. The existing namespace wildcard and superadmin rules apply.
The directory permission alone cannot authorize an action on a session.

The server derives the organizer from the staff principal. A session command can bypass the
approval queue only when the caller also holds `ref-tests:approve` and the live permission
check confirms it. Otherwise creation requires approval and stages no invitations. Each
submission checks approval again. A replay returns the original receipt without changing
the prior approval decision.

Confirm at most 200 reviewed rows and 200 questions per request. Creation sets the shared
defaults. An addition requires the current session version and an open roster. A retry requires
the failed entry IDs, their current versions and the original participant details. It cannot
replace a RefTest, change defaults or insert a new row. Incorrect matches trigger a shared
per-entry cooldown capped at five minutes and at the original seven-day deadline.

Use a fresh request ID for each new action. Save the original ID and row keys for transport
replay. A committed `examSessionReceipt` contains the session ID, committed version, accepted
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
credentials grant neither permission. Session types have no global node, participant or
subscription lookup.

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
`answerTotal`, `gradedCount`, `meanPercentage`, `withdrawnCount` and `anonymizedCount`.
Only eligible completed attempts with a recorded percentage contribute to the mean.
`specificQuestionNumbers` and `sharedQuestionIds` require `ref-tests:view-detail-questions`.
Session permissions confer no question, reporting, approval or update rights.
`RefTest.canEditParticipantDetails` requires both `ref-tests:view-detail` and
`ref-tests:update-details`. It is false for linked, anonymized, in-progress or completed
attempts. The update handler independently enforces the identity restriction.

The `RefTest.questions` field requires `ref-tests:view-detail-questions`; `ref-tests:view-detail`
alone does not expose question content or its nested identifiers. The shared `Question.id` field
also accepts the existing `questions:search` and `questions:view` permissions for their direct
question queries. `wrongQuestionIds`, `wrongAnswerIds`, and `selectedAnswerIds` remain available
to `ref-tests:view-detail` users as limited result metadata. Completion subscription events include
`selectedAnswerIds` only on the per-RefTest `ViewDetail` subscription; the global `ViewList` event
omits them.

The `refTestTimeExtended` subscription is public for participants who need to see time
extensions in real time. It requires the participant credential (`token`: the invitation or
session token) and resolves the RefTest from it; a RefTest ID alone grants no access. A
malformed, stale, unknown, or anonymized credential yields an empty stream.

`createRefTests` accepts at most 200 users and 200 questions per request. Larger requests fail
with the GraphQL error code `REFTEST_BATCH_TOO_LARGE` before any database or question-bank work,
so one `ref-tests:create` holder cannot tie up the API or the external IHF service with a single
oversized batch.

### Questions

| Permission         | Protects                                        | Type     |
| ------------------ | ----------------------------------------------- | -------- |
| `questions:search` | `searchQuestionsByNumber` query                 | Query    |
| `questions:view`   | `getQuestionsByNumber` query                    | Query    |
| `questions:*`      | Wildcard — grants all `questions:*` permissions | Wildcard |

### Audit Logs

| Permission        | Protects                                    | Type     |
| ----------------- | ------------------------------------------- | -------- |
| `audit-logs:view` | `auditLogs` query (paginated, with filters) | Query    |
| `audit-logs:*`    | Wildcard — grants all `audit-logs:*` perms  | Wildcard |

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
| `refTestByToken`             | Query        | Participant invitation or session credential; returns the `ParticipantRefTest` contract only            |
| `createRefTestSession`       | Mutation     | Participant credential (see [The Participant Invitation Token](#the-participant-invitation-token))      |
| `acceptPrivacyNotice`        | Mutation     | Participant credential                                                                                  |
| `startRefTest`               | Mutation     | Participant credential; status and deadline re-checked                                                  |
| `saveRefTestProgress`        | Mutation     | Participant credential; status and deadline re-checked                                                  |
| `completeRefTest`            | Mutation     | Participant credential; status and deadline re-checked                                                  |
| `withdrawConsent`            | Mutation     | Participant credential                                                                                  |
| `refTestTimeExtended`        | Subscription | Participant credential                                                                                  |
| `refTestSessionLock`         | Subscription | Participant session credential, revalidated every 30 seconds                                            |
| `requestPersonalDataExport`, `confirmPersonalDataExport` | Mutation | Email challenge and rate limits (see below)                                         |
| `requestPrivacyWithdrawal`, `confirmPrivacyWithdrawal`   | Mutation | Email challenge and rate limits (see below)                                         |
| `privacyNotice`              | Query        | None — returns the published privacy notice                                                             |
| `enabledLanguages`, `scoreConfiguration`, `resultsEmailDelayMinutes`, `identityProvider` | Query | None — non-sensitive UI configuration |

All public operations are subject to the [GraphQL request limits](#graphql-request-limits).

## Public Personal-Data Export Verification

The `requestPersonalDataExport` and `confirmPersonalDataExport` mutations are intentionally public,
like the existing participant lifecycle mutations; they have no `[Authorize]` policy and require no
account or Auth0 permission. The confirmation key proves control of the mailbox before an export is
queued.

The request mutation returns the same acknowledgement for matching and nonmatching addresses.
Only an address already associated with a non-anonymized participant record receives a localized
verification email. The request and confirmation operations have separate per-client-address rate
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

## Public Consent-Withdrawal Verification

The `requestPrivacyWithdrawal` and `confirmPrivacyWithdrawal` fields are public GraphQL mutations.
They intentionally have no `[Authorize]` policy or permission constant: participants do not need
an account or Auth0 permission, and control of the matching mailbox is the verification method.

`requestPrivacyWithdrawal` returns a payload containing only
`privacyWithdrawalRequestAcknowledgement.acknowledged: true`, including for unmatched, duplicate,
invalid, or rate-limited email requests. Its generated input wrapper contains a nested `input`
object with the email. Only a matching, non-anonymized participant address is queued for a
one-time challenge email; the response does not disclose a match or any RefTest data. The
confirmation input wrapper carries the one-time key.
`confirmPrivacyWithdrawal` returns a payload containing only
`privacyWithdrawalConfirmationResult.accepted`. It is true only after the withdrawal service
validates and consumes the unexpired one-time key and commits the confirmation and any required
durable processing work; invalid, expired, replayed, or rate-limited attempts return false.
Acceptance means queued, not that anonymization has completed. The public acknowledgements contain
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

1. **Superadmin**: if the user holds the `superadmin` permission, all checks succeed immediately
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

- **Mutations marked `live:` check the identity provider at call time.** Policies that use the
  `live:` prefix (every GraphQL mutation that changes RefTest, approval, deletion, email, reset, or
  update state) first consult the cached snapshot. If the cache denies the permission, the request is
  denied without a live lookup for that permission. For each required grant that passes the
  cache check, the API checks the Management API (Auth0) or Admin API (Keycloak) directly.
  `Identity:LivePermissionTimeoutSeconds` (default `2`) applies to each check. A revoked
  required grant, timeout, provider error or missing subject denies the write. A separate
  check controls whether an exam session command can skip approval. If that check fails,
  accepted attempts require approval.
- **Reads and UI visibility use the cache.** Queries and the `/Account/Permissions` snapshot use the
  cached snapshot. A revocation there is observed at the next authentication validation after the
  cached snapshot expires, with a maximum four-minute snapshot age per API process. The UI can still
  show a control for up to that long; the mutation check above is what enforces it.

Permissions are also refreshed without the cache at sign-in and when the session's tokens are
refreshed, so a user who signs in again gets current grants immediately.

When a snapshot expires, a Management API 429, outage, or other refresh failure never falls back to
the cached grants. Cookie and bearer authentication fail closed if a fresh snapshot is unavailable.
When an authenticated request reaches `/Account/Permissions` but no current snapshot is available,
the endpoint returns an empty-body `503 Service Unavailable` rather than a permission list; a
failure during authentication can instead reject the cookie or bearer authentication before the
controller runs. The UI treats any permissions-request error, including 503, as an empty permission
set and retries on its next one-minute poll while still authenticated; callers can also request an
immediate refresh after a role change.

**Token refresh.** Interactive sign-in stores the provider's refresh token in the encrypted
authentication cookie (`SaveTokens`, with the `offline_access` scope requested). When the access token
is within 60 seconds of expiry, the cookie validator exchanges the refresh token at the provider's token
endpoint (`OidcTokenRefresher`). Concurrent requests for the same session share one exchange, and a
successful result is reused for 60 seconds. Any refresh failure, including a revoked refresh token,
signs the user out. Provider prerequisites are listed in [CONFIGURATION.md](CONFIGURATION.md#identity-permission-freshness).
Concurrent refreshes that land on different replicas are not coordinated; with rotating refresh tokens
a race can end a session, which the user recovers by signing in again.

**Subscriptions.** Admin subscriptions (`refTestUpdated`, `refTestsUpdated`) re-check the live permission
every 30 seconds while a client is subscribed, even when no events arrive, and before each event that
follows a check older than 30 seconds. A revoked or unverifiable permission ends the stream with an
authorization error, and no further event payload is sent. Admin PII is therefore not delivered after
the revocation is observed, within about 30 seconds of the change.

---

## Frontend Implementation

### `PermissionsService`

Fetches permissions from `/Account/Permissions` when the user is authenticated and refreshes them every minute. Exposes a reactive `permissions` signal (`undefined` while loading) and a `hasPermission(permission)` helper.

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

Protected routes use `permissionGuard` after `authGuard`. The guard waits for permissions to load before evaluating:

```typescript
{
  path: 'ref-tests',
  canActivate: [authGuard, permissionGuard(Permissions.RefTests.ViewList)],
}
```

| Route               | Required permissions    |
| ------------------- | ----------------------- |
| `/ref-tests`        | `ref-tests:view-list`   |
| `/ref-tests/create` | `ref-tests:create`      |
| `/ref-tests/:id`    | `ref-tests:view-detail` |
| `/exam-sessions` | `ref-tests:view-list` and `ref-tests:view-exam-sessions` |
| `/exam-sessions/:id` | `ref-tests:view-list` and `ref-tests:view-exam-session` |
| `/exam-sessions/create` | Both session detail grants, `ref-tests:create` and `ref-tests:create-exam-session` |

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

The app's only cookies are the ASP.NET Core authentication cookie and short-lived OIDC correlation and nonce cookies, all set by the API (see [PRIVACY.md](PRIVACY.md#cookies)). The Angular `CookieBanner` is notice-only: it links to `/cookies` and records acknowledgement in `localStorage` under `cookie-notice-acknowledged`. It does not gate any security-relevant behavior.

## The Participant Invitation Token

An **exam session ID** identifies a sitting for authorized staff. A roster entry ID identifies
one place in it. Neither grants access. An **invitation token** opens one participant's
RefTest. The **browser session credential** lets the participant continue that same test
after consent. Both participant credentials are private and neither grants roster access.
Share only the individual invitation with its intended participant. Never use a staff
session URL as a group invitation.

A participant opens their test through a link containing an invitation token. The token is the
initial credential: there is no sign-in on that flow, because participants are not Auth0 users.

Participant token queries and lifecycle mutations use the dedicated `ParticipantRefTest` GraphQL
contract rather than the administrator `RefTest` type. This keeps administrator authorization rules
and fields isolated from the anonymous participant flow. Answer correctness is omitted while a test
is in progress and requested only after the RefTest is completed; participant answers are randomized
deterministically per RefTest so the order remains stable across refreshes and result review.

The public `createRefTestSession` mutation exchanges an invitation or existing session credential
for a fresh, data-protected session credential after the participant has accepted the privacy
notice. It intentionally has no `[Authorize]` policy or permission constant; possession of the
participant credential is the authorization method. Test operations then use the session credential.
Pending session credentials have a 12-hour window to start the test. When a test starts within that
window, the credential remains valid until one hour after the current test deadline; this deadline
is rechecked against the RefTest on participant requests, including after an administrative time
extension. Credentials issued while a test is in progress are valid for at least 12 hours or until
one hour after the deadline, whichever is later. All session credentials are bound to the RefTest ID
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
exposure, while the original invitation credential remains usable until an operator rotates it or
the record is anonymized.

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
