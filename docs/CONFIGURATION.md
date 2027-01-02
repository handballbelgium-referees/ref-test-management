# Configuration Reference

Full reference for `RefTestManagement.Api/appsettings.json`. For local development, prefer [.NET User Secrets](https://learn.microsoft.com/aspnet/core/security/app-secrets) over editing `appsettings.json` directly — see [Using User Secrets](#using-user-secrets) below. Deployment-specific setup is in [docs/DEPLOYMENT.md](DEPLOYMENT.md).

See the [application settings guide](APPLICATION-SETTINGS.md) for the complete
configuration matrix, editable defaults, lock examples and rollout procedure.
This API example supplies inherited values for the API process. Provision the
separate Worker independently. Keep editable defaults and locks aligned across hosts.
The [feature toggle catalog](FEATURE-TOGGLES.md) lists the optional controls. For
example, `Features__CreateSessions=false` supplies the deployment default on both
roles. To enforce that default even when an override exists, include
`Features:CreateSessions` in the indexed `ApplicationSettings__LockedKeys` list.

## Full Example

```json
{
  "Hosting": {
    "Mode": "All",
    "Provider": "Local"
  },
  "State": {
    "Mode": "Local"
  },
  "DatabaseProvider": "SqlServer",
  "ConnectionStrings": {
    "RefTestManagement": "Server=localhost;Database=RefTestManagement;Trusted_Connection=True;TrustServerCertificate=True;"
  },
  "Identity": {
    "Provider": "Auth0",
    "Auth0": {
      "Domain": "your-tenant.auth0.com",
      "ClientId": "your-client-id",
      "ClientSecret": "your-client-secret",
      "Audience": "your-api-identifier",
      "ManagementClientId": "your-m2m-client-id",
      "ManagementClientSecret": "your-m2m-client-secret"
    }
  },
  "EmailTrust": {
    "ApplicationOrigin": "https://localhost:7039"
  },
  "EmailConfiguration": {
    "BaseUrl": "https://localhost:7039",
    "BrevoApiKey": "your-brevo-api-key",
    "BrevoApiUrl": "https://api.brevo.com/v3",
    "FromEmail": "noreply@yourdomain.com",
    "FromName": "IHF RefTest",
    "ScheduledDelayMinutes": 0
  },
  "RulesQuestions": {
    "Url": "https://your-question-bank-api.com/graphql"
  },
  "LanguageConfiguration": {
    "DefaultPhraseLanguage": "en",
    "EnabledLanguages": ["en", "nl", "fr", "de"]
  },
  "ScoreConfiguration": {
    "PassingPercentage": 80,
    "Correct": 1,
    "InCorrect": -1,
    "NotAnswered": 0,
    "NegativeScore": false,
    "PenalizeGuessingStrategy": false
  },
  "ReportConfiguration": {
    "RecipientEmails": []
  },
  "PrivacyConfiguration": {
    "ControllerName": "Your Name",
    "ControllerAddress": "Your Address",
    "ContactEmail": "privacy@yourdomain.com",
    "NoticeVersion": "1.0",
    "NoticeEffectiveDate": "2026-08-03",
    "RetentionYears": 3
  },
  "PrivacyChallengeConfiguration": {
    "PrivacyChallengeKeyLifetimeHours": 24,
    "RateLimitWindowSeconds": 60,
    "RequestRateLimitPermitLimit": 5,
    "ConfirmationRateLimitPermitLimit": 10,
    "CleanupIntervalMinutes": 15
  },
  "RefTestExpirationConfiguration": {
    "ExpirationCheckIntervalMinutes": 5,
    "StartupDelaySeconds": 30,
    "ExpirationIfNotStarted": "7.00:00:00"
  },
  "BackgroundJobConfiguration": {
    "PollingIntervalSeconds": 5,
    "LockDurationMinutes": 5,
    "MaxAttempts": 3,
    "BatchSize": 10,
    "StartupDelaySeconds": 10,
    "EnableCleanup": true,
    "CleanupIntervalHours": 24,
    "RetainCompletedJobsDays": 7,
    "RetainFailedJobsDays": 30
  },
  "AuditLogConfiguration": {
    "EnableCleanup": true,
    "CleanupIntervalHours": 24,
    "RetentionDays": 90
  },
  "GraphQlLimitsConfiguration": {
    "EnforceCostLimits": true,
    "MaxFieldCost": 20000,
    "MaxTypeCost": 5000,
    "EnableRateLimiting": true,
    "RateLimitPermitLimit": 300,
    "RateLimitWindowSeconds": 60,
    "RateLimitQueueLimit": 20
  }
}
```

### Hosting mode and shared state

`Hosting:Mode` controls which processes run the background services. The API accepts `All` or
`Api`; the Worker executable requires `Worker`. Run the API in `All` mode for one combined process,
or run the API in `Api` mode with a separate Worker in `Worker` mode:

| Value | API executable | Worker executable |
| ----- | ------------- | ----------------- |
| `All` | HTTP API and background services (default) | Rejected |
| `Api` | HTTP API only | Rejected |
| `Worker` | Rejected | Background services only; no HTTP listener |

`State:Mode` is provider-neutral. `Local` keeps subscriptions, session locks, and the privacy
challenge limiter in-process; use it only with one API instance and no separate Worker.
`Shared` requires an authenticated TLS Redis endpoint and Redis-backed privacy challenge limiting.
Use `Shared` for API/Worker split deployments or any API scale-out: Worker-published events must
reach API subscribers, and a participant's session lock and privacy limiter must be shared too.
The Worker executable rejects `Local`.

Set `RedisConfiguration:Endpoint` to an authenticated TLS URI (`rediss://:password@host:port`).
`RedisConfiguration:AuthenticationMode` defaults to `Password`. Azure split mode can use `Token`
and an attached user-assigned identity.
The API and Worker use one shared connection for Hot Chocolate pub/sub, the 90-second participant
session-lock lease, and the Redis privacy limiter. The endpoint is required when `State:Mode=Shared`
or the privacy limiter backend is `Redis`; it is otherwise optional. Provide it through the hosting
environment or a secret reference, never source control. Use Redis 7.0 or later and a dedicated
deployment/ACL namespace for this application; grant the limiter and session-lock commands plus
`PUBLISH` and `SUBSCRIBE` for pub/sub.

`Hosting:Provider` selects the host's Data Protection key-encryption adapter. It defaults to
`Local` for development. The current values are `Local` and `Azure`; this setting
selects the host adapter, not the database or combined/split topology. The database-backed key ring
is always used; API and Worker must point to the same database and retain the `RefTestManagement`
application name. Set `Azure` for Azure App Service deployments to wrap key-ring entries with Azure Key Vault. Configure
`Azure:KeyVault:DataProtectionKeyIdentifier` as an HTTPS, versionless key URI (for example
`https://<vault>.vault.azure.net/keys/<name>`). An optional
`Azure:KeyVault:ManagedIdentityClientId` selects a user-assigned identity; otherwise the adapter
uses the system-assigned managed identity. Grant that identity the Key Vault Crypto User role, and
retain old Key Vault key versions while any data-protection key references them.

Other cloud providers should supply their own host adapter rather than changing `Hosting:Mode` or
`State:Mode`.

Subscription events are live-refresh hints published after the change commits. Publishing is best
effort: during a Redis outage the change still succeeds, a warning is logged, and open screens
catch up on their next query. Emails do not depend on this; they are queued as jobs in the same
transaction as the change.

### Shared privacy challenge limiter

`PrivacyChallengeConfiguration:RateLimitBackend` defaults to `Local`, which uses process-local
state and is safe only when exactly one API instance is running. Select `Redis` and configure
`RedisConfiguration:Endpoint` and `PrivacyChallengeConfiguration:HmacSecret` before selecting
`State:Mode=Shared`; `Shared` requires the Redis limiter, and `Redis` without an endpoint fails at
startup. The limiter uses an atomic `MULTI`/`EXEC` transaction with `INCR`,
conditional `EXPIRE`/`PEXPIRE NX` (`ExpireWhen.HasNoExpiry`), and `PTTL` verification; grant the
configured identity permission for those commands. Operations have a one-second deadline, do not
retry in application code, and deny only the privacy challenge operation during an outage. Provide
the HMAC secret like the endpoint; rotating it changes all active bucket keys and effectively
resets quotas.

Configure a reachable shared Redis service in both API and Worker environments before selecting
`State:Mode=Shared`; this application does not provision infrastructure. Before rollout, verify
ingress proxy addresses/networks in `ForwardedHeadersConfiguration` and verify that the trusted
client-IP resolver returns the actual client address. Do not trust forwarded headers from untrusted
peers. GraphQL rate limits remain per API instance, so deployments that scale the API horizontally
need a shared/global GraphQL limiter.

## Sections

The API validates each settings section below when it starts, and refuses to start if a value is
out of range; the error names the section. Besides the rules listed per section, these bounds
apply:

| Section                          | Rule                                                                                                                                       |
| -------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------ |
| `BackgroundJobConfiguration`     | `PollingIntervalSeconds`, `LockDurationMinutes`, `MaxAttempts`, `BatchSize`, `CleanupIntervalHours` ≥ 1; `StartupDelaySeconds` and the `Retain*Days` values ≥ 0 |
| `EmailTrust` | Required application origin and optional logo origin. Only the two documented scalar keys are accepted. |
| `EmailConfiguration` | Approved HTTPS origins, fixed Brevo base and `ScheduledDelayMinutes` ≥ 0 |
| `GraphQlLimitsConfiguration`     | `MaxFieldCost`, `MaxTypeCost`, `MaxExecutionDepth`, `RateLimitPermitLimit`, `RateLimitWindowSeconds` ≥ 1; `RateLimitQueueLimit` ≥ 0                            |
| `ScoreConfiguration`             | All six [scoring values and combinations](#scoreconfiguration) must be valid |
| `RefTestExpirationConfiguration` | `ExpirationCheckIntervalMinutes` ≥ 1, `StartupDelaySeconds` ≥ 0, `ExpirationIfNotStarted` in whole seconds from 1 second to 3650 days |
| `ForwardedHeadersConfiguration`  | `ForwardLimit` ≥ 1                                                                                                                         |

### ApplicationSettings

These deployment-only arrays are optional. Supply contiguous zero-based indexes
in environment variables. Use the same values on every host.

| Key | Meaning | If omitted |
| --- | --- | --- |
| `LockedKeys` | Distinct editable key names, for example `ApplicationSettings__LockedKeys__0=ScoreConfiguration:PassingPercentage` | No locks |
| `ExpectedHosts` | One role per instance, for example `ApplicationSettings__ExpectedHosts__0=All` | One combined All, or one Api and one Worker in split mode |

Each process binds its inherited inputs on startup. For an editable key, a lock
enforces that value. Otherwise a saved override takes precedence over deployment
configuration, including Azure environment variables. Restoring inheritance removes
the override. A lock masks it until the lock is removed. See the [combined and
split examples](APPLICATION-SETTINGS.md#deployment-examples) before scaling.

### Hosting

| Key | Description | Default |
| --- | --- | --- |
| `Mode` | API executable role: `All` (HTTP and workers) or `Api` (HTTP only); the Worker executable requires `Worker` | `All` for API, `Worker` for Worker |
| `Provider` | Data Protection key-encryption adapter selected by the host | `Local` |

Set `Hosting:Provider=Azure` in Azure deployments. The Azure adapter requires
`Azure:KeyVault:DataProtectionKeyIdentifier`; see [Data Protection key ring](SECURITY.md#data-protection-key-ring).
Future providers must add their own host adapter.

### State

| Key | Description | Default |
| --- | --- | --- |
| `Mode` | `Local` for a single API with no separate Worker; `Shared` for API/Worker split or API scale-out | `Local` |

`Shared` requires Redis and `PrivacyChallengeConfiguration:RateLimitBackend=Redis`. The Worker
executable requires `Shared`. These settings are independent of the cloud provider and container
platform; do not use platform environment variables to infer the state topology.

### DatabaseProvider

| Key                | Description                           | Required | Default       |
| ------------------ | ------------------------------------- | -------- | ------------- |
| `DatabaseProvider` | Selects the EF Core database provider | No       | `"SqlServer"` |

The application supports the database providers below; this repository does not provision Azure
database resources. Configure database services and backups through the hosting provider or
operator. Shared-state/split mode requires a TLS Redis endpoint.

Valid values:

| Value        | Provider                                        | Connection string format                                                       |
| ------------ | ----------------------------------------------- | ------------------------------------------------------------------------------ |
| `SqlServer`  | SQL Server / Azure SQL                          | `Server=...;Database=...;Trusted_Connection=True;TrustServerCertificate=True;` |
| `PostgreSQL` | PostgreSQL (via Npgsql)                         | `Host=...;Database=...;Username=...;Password=...`                              |
| `SQLite`     | SQLite                                          | `Data Source=RefTestManagement.db`                                             |
| `MySQL`      | MySQL / MariaDB (via MySql.EntityFrameworkCore) | `Server=...;Database=...;User=...;Password=...;`                               |

For managed database services, use a provider connection string with TLS and full
server-certificate validation.

With Microsoft.Data.SqlClient 7 or later, Azure SQL connection strings that use
`Authentication=Active Directory Default` require
`Microsoft.Data.SqlClient.Extensions.Azure`. The SQL Server provider project
includes this package for the API, worker, and migration tooling.

### ConnectionStrings

| Key                 | Description                                                       | Required |
| ------------------- | ----------------------------------------------------------------- | -------- |
| `RefTestManagement` | Database connection string (format depends on `DatabaseProvider`) | Yes      |

### Auth0

| Key                      | Description                                                              | Required |
| ------------------------ | ------------------------------------------------------------------------ | -------- |
| `Domain`                 | Auth0 tenant domain                                                      | Yes      |
| `ClientId`               | Auth0 OIDC application client ID used for interactive sign-in and sign-out | Yes      |
| `ClientSecret`           | Auth0 application client secret                                          | Yes      |
| `Audience`               | Auth0 API identifier                                                     | Yes      |
| `ManagementClientId`     | Client ID for a Machine-to-Machine app authorized for the Management API | Yes      |
| `ManagementClientSecret` | Secret for the Management API M2M app                                    | Yes      |

`ClientId` identifies the OIDC application; it is not the API token audience. `Audience` is the
Auth0 API resource-server identifier sent during OIDC sign-in and validated on bearer tokens.
`ManagementClientId` and `ManagementClientSecret` belong to a separate machine-to-machine app.

The Management API credentials are used by `RefTestManagement.Auth0` to sync permissions shortly after startup (`PermissionSyncService`, running in the background), resolve approvers by permission, and refresh each user's effective permissions for authorization. The refresh uses the existing machine-to-machine client-credentials flow. End-user sign-in refreshes the user's token separately through the refresh-token flow described in [Identity permission freshness](#identity-permission-freshness).

Startup permission sync skips with a sanitized warning when required Auth0 configuration is missing.
Transient network errors, timeouts, circuit-breaker rejections, and HTTP 408/429/5xx responses
trigger at most four retries of the sync operation (five operation attempts total), with 2, 4, 8,
and 16 second delays. Persistent failure is reported through a sanitized warning without blocking
startup; shutdown cancels a pending retry delay.

#### Management API access and permission freshness

The current Auth0 endpoint reference documents these least-privilege Management API scopes:

- Refresh current effective grants with `read:users` for `GET /api/v2/users/{id}` and
  `GET /api/v2/users/{id}/permissions`, `read:users read:roles read:role_members` for
  `GET /api/v2/users/{id}/roles`, and `read:roles` for
  `GET /api/v2/roles/{id}/permissions`. See Auth0's [Get a User](https://auth0.com/docs/api/management/v2/users/get-users-by-id),
  [Get a User's Permissions](https://auth0.com/docs/api/management/v2/users/get-permissions),
  [Get a user's roles](https://auth0.com/docs/api/management/v2/users/get-user-roles), and
  [Get permissions granted by role](https://auth0.com/docs/api/management/v2/roles/get-role-permission)
  references.
- Resolve approvers in `GetUsersWithPermissionAsync` (Keycloak equivalent: see [Keycloak user lookup](KEYCLOAK.md#user-lookup)) with `read:roles` for
  `GET /api/v2/roles` and `/api/v2/roles/{id}/permissions`, `read:users read:roles read:role_members` for
  `GET /api/v2/roles/{id}/users`, and `read:users` for `GET /api/v2/users` and
  `/api/v2/users/{id}/permissions`. See Auth0's [Get roles](https://auth0.com/docs/api/management/v2/roles/get-roles),
  [Get a role's users](https://auth0.com/docs/api/management/v2/roles/get-role-user), [List or
  Search Users](https://auth0.com/docs/api/management/v2/users/get-users), and permissions
  references above.
- Sync the API resource server at startup with `read:resource_servers` for
  `GET /api/v2/resource-servers` and `update:resource_servers` for
  `PATCH /api/v2/resource-servers/{id}`. See Auth0's [Get resource servers](https://auth0.com/docs/api/management/v2/resource-servers/get-resource-servers)
  and [Update a resource server](https://auth0.com/docs/api/management/v2/resource-servers/patch-resource-servers-by-id)
  references.

The application does not write user metadata, assign users to roles, or request unrelated
Management API access. The M2M scope grant in the target tenant was not inspected; confirm the
application is authorized for the scopes above before deployment. If any are missing, an Auth0
administrator must authorize them for the M2M application.

Successful permission snapshots are cached per user and API process for `Identity:PermissionCacheSeconds`
seconds (default `240`, must be positive). Shorter values pick up role changes sooner at the cost of more
identity-provider API calls. Concurrent checks for one user share a snapshot refresh, and an internal limit permits at most
four simultaneous refreshes per API process. Expired snapshots are never reused after a refresh
failure; authorization fails closed. Tenant/plan rate limits were not verified, and no quota figure is assumed.
Monitor the Auth0
tenant's own rate-limit signals and verify its operational limits before rollout.

### Identity permission freshness

| Key                                               | Purpose                                                                                       | Default |
| ------------------------------------------------- | --------------------------------------------------------------------------------------------- | ------- |
| `Identity:LivePermissionTimeoutSeconds`           | Timeout for the live identity-provider check on `live:` mutation policies. Must be positive. | `2`     |

- **Mutations** (`live:` policies) check each required permission directly with the provider after
  the cache grants it. A timeout or provider failure on a required grant denies the write.
  Allow for multiple lookups per session command, including replays. Creation checks two
  required grants, additions and retries check four, and bypassing approval requires a
  separate live check. The timeout applies to each check individually.
- **Subscriptions** re-check the live permission every 30 seconds (fixed constant, not configurable) and before
  events that follow a check older than 30 seconds.
- **Sign-in and token refresh** force a fresh permission snapshot, bypassing the cache. The authentication
  cookie refreshes its access token when it is within 60 seconds of expiry (fixed).

Refresh tokens are requested with `offline_access`, and both providers must issue them to the web client:

- **Auth0:** enable the *Refresh Token* grant on the application (Application → Advanced Settings → Grant Types),
  and include `offline_access` in the allowed scopes.   Rotation support is not verified against a live tenant;
    confirm the tenant's rotation setting before rollout.
- **Keycloak:** the `offline_access` client scope must be assigned to the client in use (documented as `reftest-beta` in [KEYCLOAK.md](KEYCLOAK.md)).
  Confirm that the realm's SSO and offline session limits suit the expected session length.

If the provider issues no refresh token, the access token cannot be renewed: the user is signed out when it nears
expiry (60 seconds before) and must sign in again.

### EmailTrust

Every normal API, combined host and Worker validates the effective destinations at startup.
Provision trust independently of the URLs being checked. For example, a synthetic deployment
using the application for both links and logos can set these two environment variables.

```text
EmailTrust__ApplicationOrigin=https://exam.example.invalid
EmailConfiguration__BaseUrl=https://exam.example.invalid
```

- `EmailTrust:ApplicationOrigin` is required. `EmailConfiguration:BaseUrl` must match that exact origin.
- `EmailTrust:LogoOrigin` is optional. For a separate asset host, provision
  `EmailTrust__LogoOrigin` independently and set `EmailConfiguration__LogoBaseUrl` to the approved
  HTTPS origin. A supplied approval must be valid even when unused. Omit both or leave both
  empty to keep the default. The fixed asset path is `/RefTest-logo.png`.
- Use a single absolute HTTPS origin with a multi-label ASCII DNS name, an optional decimal
  port from 1 to 65535 without leading zeros and at most one final slash. Scheme and host ignore
  case. Explicit port 443 matches the implicit default. Every other port must match exactly.
  No subpaths, query strings, fragments, user information, wildcards, trailing dots, whitespace,
  escapes, local names or IP addresses. Azure testing uses the same rules as production.
- The example at the top uses the local exception. Only Development with the Local provider
  permits matching HTTPS origins on `localhost`, `127.0.0.1` or `[::1]`. These names are distinct.
  With a loopback application and no logo override both roles use the packaged PNG offline.
  An explicit logo override still requires an approved HTTPS origin.
- Unexpected trust keys, command-line trust overrides, nested values in these URL fields and
  an invalid effective value stop startup. Changes require a restart. The dedicated migration
  and offline notice commands remain independent. See [cutover](DEPLOYMENT.md#trusted-mail-destinations)
  and [field diagnostics](OPERATIONAL-DIAGNOSTICS.md#mail-startup-failures).

### EmailConfiguration

| Key                     | Description                                  | Required | Default |
| ----------------------- | -------------------------------------------- | -------- | ------- |
| `BaseUrl` | Public application origin approved by [EmailTrust](#emailtrust) | Yes | None |
| `LogoBaseUrl` | Approved logo origin | No | Application origin or local bundle |
| `BrevoApiKey` | Deployment secret needed to send mail | For delivery | None |
| `BrevoApiUrl` | Only `https://api.brevo.com/v3`, optional final slash and default port, exact path case | No | `https://api.brevo.com/v3` |
| `FromEmail`             | Sender email address                         | Yes      | –       |
| `FromName`              | Sender display name                          | Yes      | –       |
| `ScheduledDelayMinutes` | Delay in minutes for newly planned automatic result mail | No | `0` |

Use `EmailConfiguration__BrevoApiUrl` only for the official base. The sender posts once to
`https://api.brevo.com/v3/smtp/email`. The mail and logo clients refuse redirects and cookies.

Emails sent by background jobs carry a Brevo `idempotencyKey` derived from the job, recipient and
subject. If a send's response is lost and the job retries, Brevo recognises the key (it remembers
keys for 30 minutes) and answers `duplicate_parameter`, which the API treats as accepted.
For result mail, an uncertain response after dispatch requires
[reconciliation](DEPLOYMENT.md#publication-monitoring-and-recovery) before another send.
Emails sent directly by a request, outside a job, carry no key.

### RulesQuestions

| Key   | Description                                 | Required |
| ----- | ------------------------------------------- | -------- |
| `Url` | External IHF question-bank GraphQL endpoint | Yes      |

### LanguageConfiguration

| Key                     | Description                                         | Required | Default  |
| ----------------------- | --------------------------------------------------- | -------- | -------- |
| `DefaultPhraseLanguage` | Default language for question phrasing              | Yes      | –        |
| `EnabledLanguages`      | Array of enabled UI languages (`en`/`nl`/`fr`/`de`) | No       | all four |

Unsupported non-empty `EnabledLanguages` values cause the API to fail startup with a configuration error.
The settings editor requires an ordered, nonempty selection with the effective
IHF phrase language. New app loads and newly rendered material use the new list.
An open exam keeps its selected language.

### ScoreConfiguration

The API and worker validate these deployment defaults at startup. Keep them consistent
across replicas. Use the exact key spelling, for example `ScoreConfiguration__InCorrect`
in an environment variable.

| Key | Allowed values | Default | Meaning |
| --- | --- | --- | --- |
| `PassingPercentage` | Integer from `0` to `100` | `80` | Minimum percentage to pass, inclusive |
| `Correct` | Fixed at `1` | `1` | Points for each correct selection |
| `InCorrect` | `0` or `-1` | `-1` | Points for each wrong selection |
| `NotAnswered` | `0` or `-1` | `0` | Points for each missed correct answer |
| `NegativeScore` | Boolean | `false` | Allow a question to contribute negative points. Otherwise each question has a floor of zero. |
| `PenalizeGuessingStrategy` | Boolean | `false` | Award zero points for a question when every answer is selected. Otherwise apply the usual scoring rules. |

When `InCorrect` is `0`, set `PenalizeGuessingStrategy` to `true`. When both penalties
are `0`, also set `NegativeScore` to `false`. The same checks apply to custom rules.

**When rules become final.** A new draft loads the current defaults. Staff can review
them or [customize scoring](SECURITY.md#assigning-scoring-permissions) for that creation.
Confirmation freezes one policy for the batch or session. Each created attempt stores
its own copy. Approval, rescheduling, extensions, resets and revival preserve known
rules. Session additions and failed-entry retries use the original session policy,
even if no attempt succeeded initially. Changing the defaults only affects new
confirmations and explicit adoption for legacy attempts.

**Reading a result.** IHF supplies the points and total. The application compares
`points × 100` with `PassingPercentage × total` before rounding. The fully correct
question count is separate. Selecting one of two correct answers and nothing else
earns 1 of 2 points under the defaults. With negative marking enabled, one wrong
selection and no correct selections can earn −1 point.

| Recorded result | Meaning |
| --- | --- |
| `PASSED` | The score reached the saved pass mark. A score of 3/4 passes at 70% and 75%. A score of 0/4 passes at 0%. |
| `FAILED` | The score fell short. A score of 3/4 fails at 80%, 2/3 fails at 67%, and −1/4 fails at 0%. |
| `POLICY_UNKNOWN` | A historical score, including zero, is available. The original rules are unknown, so there is no verdict or pass mark. |
| `UNGRADED` | There is no recorded grade. Leave the score and verdict empty. |

Manual submission and expiry use the same policy. If IHF scoring is unavailable,
the application leaves the attempt ungraded until completion succeeds. Result views,
email, PDFs and spreadsheet reports use the recorded outcome. Numeric performance
bands are independent of the pass mark. A later report cannot regrade the attempt.

### Result publication

[`RefTestPublicationDefaults`](../RefTestManagement.Application/RefTests/RefTestPublicationDefaults.cs)
supplies the built-in revision 1 policy. Both scopes default to scores on completion.
Standalone answers default to manual release and session answers to session close.
Set optional `PublicationDefaults:Standalone:Score`, `PublicationDefaults:Standalone:Review`,
`PublicationDefaults:Session:Score` and `PublicationDefaults:Session:Review` using
[valid mode names and combinations](APPLICATION-SETTINGS.md#when-changes-take-effect).
Editors can override unlocked defaults. The staff query `publicationDefaults`
supplies the effective pair and policy revision for
the requested scope. See the [complete matrix](../README.md#publishing-results)
and [override grant](SECURITY.md#assigning-publication-permissions).

Confirmation freezes the policy per attempt and in the sitting's settings, even if
every initial row fails. Approval leaves it intact. Additions and retries inherit
the sitting's pair. Changes to defaults affect future confirmations only. Schedules,
notification preferences and publication are independent.

The server stores UTC instants and the UI displays Brussels time. A session checks
the latest default or effective individual start deadline over the entire active
roster, including unstarted, pending-approval and rejected attempts. Legacy windows
use [the existing expiry rules](#reftestexpirationconfiguration). Failed rows without
a RefTest and excluded or anonymized entries add no deadline. The expiration worker
owns timeout, extensions, submission grace and grading. A due check can record
closure only once no active attempt is running. A deadline alone releases nothing.
An eligible [reopening](../README.md#releasing-a-manual-result) starts a new cycle.

[`EmailConfiguration:ScheduledDelayMinutes`](#emailconfiguration) delays automatic
delivery from the relevant release. A review replaces a still-queued automatic score
message and keeps its due time, or becomes due immediately if that time has passed.
Turning automation off suppresses outstanding automatic sends at dispatch. Turning it
on after completion checks the currently released content and prior delivery history.
An explicit send requests only the scope already released.

### ReportConfiguration

| Key               | Description                                | Default |
| ----------------- | ------------------------------------------ | ------- |
| `RecipientEmails` | Approved recipients for staff reports | `[]`    |

Supply the same list on each API and Worker, including a split deployment.
The API checks recipients when requesting a report. The Worker rechecks them
before delivery. The host compatibility check covers editable defaults and locks,
so verify this deployment-only list separately. Keep it out of settings exports,
diagnostics and rollout evidence. Missing or removed destinations can require
a fresh request. Newly added destinations cannot join an earlier request.

The [attachment controls](FEATURE-TOGGLES.md#approvals-and-staff-reports) can
enable PDF, Excel or both. The client confirms the available set with
`expectedFormats`. A changed set requires review again. Clients that omit the
field receive the formats allowed at admission. Queued work cannot gain files
later. A report that loses a required format at dispatch needs a new request.

### PrivacyConfiguration

| Key                   | Description                                                               | Default |
| --------------------- | ------------------------------------------------------------------------- | ------- |
| `ControllerName`      | Data controller name shown in the privacy notice                          | –       |
| `ControllerAddress`   | Data controller correspondence address                                    | –       |
| `ContactEmail`        | Privacy contact email                                                     | –       |
| `NoticeVersion`       | Proposed publication version, unique after normalization                  | –       |
| `NoticeEffectiveDate` | Proposed publication date, effective at Brussels midnight                 | –       |
| `RetentionYears`      | Years to retain terminal RefTests before automatic anonymization; accepted range is 1–3 years | `3` |

`RetentionYears` applies to terminal RefTests. Each [reusable membership](PRIVACY.md#reusable-participant-groups)
has a separate fixed lifetime of 12 calendar months after its last explicit
confirmation in UTC. The daily retention process deletes expired memberships
independently of challenge cleanup and both group switches.

### Publishing a privacy notice

A deployment supplies the six `PrivacyConfiguration` fields above and the effective
`Identity:Provider` for staff authentication. The published API package
supplies `wwwroot/i18n/{en,nl,fr,de}.json`. A provider setting such as
`PrivacyConfiguration__NoticeVersion` supplies publication input. Changing it or
restarting a host does not change the notice that participants see. All API hosts
use the same archive on the primary database. The retention job continues to use
its configured lifetime. Compare that lifetime and the controller and contact
information with the disclosures before allowing starts.

Preview and publication use the same provider selection as the public
`identityProvider` query. The command replaces exactly one `{{identityProvider}}`
in each language's `privacy.recipients.body` with the canonical name, Auth0 or
Keycloak. An absent or blank setting selects Auth0. An unsupported provider,
a hardcoded name or a missing or repeated placeholder prevents publication.
Only the public display name enters the text. Participants still use their
invitation link without signing in.

The four rendered translations are part of the reviewed digest. Changing
providers between review and publication invalidates that digest. Existing
editions always retain their original wording. Before a provider change,
coordinate a new version, review and effective date with the
[deployment cutover](DEPLOYMENT.md#privacy-notice-cutover).

1. Complete the [cutover checks](DEPLOYMENT.md#privacy-notice-cutover). Run the
   commands from the **API distribution directory**, in an authorized operator
   environment pointing to the intended migrated primary. Do not pass credentials
   on the command line. Supply all four files even if the application currently
   offers fewer languages. A missing, incomplete or malformed translation stops
   publication.
2. Choose a new version of 1–32 ASCII characters, starting with a letter or digit.
   Subsequent characters may also be a period, hyphen or underscore. Versions are
   normalized to lowercase. Never reuse a previous version, including a legacy
   value. Specify the effective calendar date in `yyyy-MM-dd` form. The first
   edition can be effective immediately if its midnight has already passed.
   Each subsequent edition must have a later date than every scheduled edition
   and be published **before** its own midnight in Europe/Brussels.
3. Preview interactively, once per candidate. The check is read-only. Inspect
   all four rendered documents, confirmation statements, link labels, public
   values, version and effective date. Keep the approved uppercase digest and
   intended environment in the controller's restricted release record. Redirected
   output omits the rendered documents, so it cannot replace the human review.

   ```powershell
   dotnet RefTestManagement.Api.dll --check-privacy-notice
   ```

4. Once authorized, supply the independently reviewed digest as `$reviewedDigest`.
   Use the same distribution and configuration. If the check or command fails,
   investigate the package, selected primary and approved input before proceeding.

   ```powershell
   dotnet RefTestManagement.Api.dll --publish-privacy-notice --expected-digest $reviewedDigest
   if ($LASTEXITCODE -ne 0) { throw 'Publication was not confirmed' }
   dotnet RefTestManagement.Api.dll --check-privacy-notice
   ```

5. Compare the candidate version, date and digest to the private approval.
   Record the confirmed public revision ID. Compare `Matching publication`
   to this ID and `Current` to the expected active ID, on every serving host.
   A successful check alone is insufficient. A missing candidate can print
   `absent` and an absent or unsupported current edition can print `unavailable`.
   For a future publication, the previous ID must remain current until the new
   boundary. Verify again after the boundary.

An identical publication retry returns the existing ID without another event.
After an interrupted command, check first and retry only the exact approved
package if needed. Stop on any conflict. A changed sentence, contact, date or
retention disclosure needs a newly approved version. The operator command cannot
edit or withdraw previous translations, run schema migrations or create historical
acceptances. The UI offers no publication or bypass switch.

### PrivacyChallengeConfiguration

Controls public personal-data export and consent-withdrawal verification. For example,
`PrivacyChallengeConfiguration:PrivacyChallengeKeyLifetimeHours` (environment variable
`PrivacyChallengeConfiguration__PrivacyChallengeKeyLifetimeHours`) sets how long an emailed
verification key remains valid for either flow. The API validates these values at startup and
rejects invalid configuration. Deployments must use the `PrivacyChallengeConfiguration` section.

| Key                                   | Description                                                         | Default | Validation                    |
| ------------------------------------- | ------------------------------------------------------------------- | ------- | ----------------------------- |
| `PrivacyChallengeKeyLifetimeHours`    | Shared lifetime of export/withdrawal verification keys, in hours    | `24`    | `1` through `168`, inclusive  |
| `RateLimitWindowSeconds`              | Fixed-window duration for each public privacy request operation    | `60`    | Positive integer              |
| `RequestRateLimitPermitLimit`         | Request challenges allowed per client address per window           | `5`     | Positive integer              |
| `ConfirmationRateLimitPermitLimit`    | Confirmation attempts allowed per client address per window        | `10`    | Positive integer              |
| `CleanupIntervalMinutes`              | Cleanup interval for challenges, completed targets and expired roster retry checks | `15` | Positive integer |

Expired, unverified challenges have their recipient and key data cleared by background cleanup;
their rows remain as non-identifying lifecycle metadata. Completed withdrawal target rows are
deleted by cleanup. See [docs/PRIVACY.md](PRIVACY.md) for the export flow, audit lifecycle, and
provider-retention limits.

### RefTestExpirationConfiguration

| Key                              | Description                                           | Default               |
| -------------------------------- | ----------------------------------------------------- | --------------------- |
| `ExpirationCheckIntervalMinutes` | How often to check for expired tests                  | `5`                   |
| `StartupDelaySeconds`            | Delay before the first check                          | `30`                  |
| `ExpirationIfNotStarted`         | Default start window from opening (`d.hh:mm:ss`)      | `7.00:00:00` (7 days) |

Use whole seconds from one second through 3650 days. The [scheduling migration](#exam-scheduling-migration)
allows each attempt to store its own deadline. The server allows a start at opening and rejects
one at the deadline. The background check interval only affects when a worker processes due rows.

| Attempt | Start deadline |
| --- | --- |
| Stored window | `StartBeforeUtc` stays fixed when the configured default changes. Relative validity is resolved once from opening. |
| Legacy pending, no opening | `CreatedAt + ExpirationIfNotStarted` |
| Legacy pending, scheduled | The later of `CreatedAt` and `ScheduledAt`, plus `ExpirationIfNotStarted`. This preserves a later approval anchor on existing rows. |
| Awaiting approval or rejected | The pending expiry sweep ignores these states. A stored deadline still limits eligibility for approval. |
| Already running | The participant keeps the full duration from actual start, including approved extensions and the existing 60-second server grace for finalization. |
| Completed, expired or anonymized | No schedule migration or expiry scan reopens the attempt. |

For example, an invitation on 1 February for an opening on 11 February at 09:00 UTC
with seven days of validity permits starts until just before 18 February at 09:00 UTC.
Seven days means 168 elapsed hours, even across a daylight-saving transition. A fixed local
deadline instead uses the supplied zone and offset. Skipped local times are invalid. For a
repeated hour, supply the offset for the intended occurrence.

**New attempts.** The [schedule editor](../README.md#scheduling-an-exam) seeds the relative
interval from the effective `ExpirationIfNotStarted` value, initially seven days. It sends
an explicit interval or a fixed cutoff. The same default applies when a new creation
omits both. A change to this default preserves manual edits and stored deadlines.
A batch resolves an immediate opening once at server confirmation,
even when approval is outstanding. Later additions and retries inherit the session's current
absolute dates. They do not restart validity. A schedule edit requires an explicit interval
or fixed cutoff. See [rescheduling permissions](SECURITY.md#reftests).

**Older clients and data.** Supply the legacy `scheduledAt` or the new `schedule` input,
never both. Legacy creation treats the date as a UTC opening and, when automatic invitations
are enabled, the dispatch time. Existing filters still refer to the original opening column.
Reading an old attempt or session leaves it untouched. For an old session without a stored
window, new entries use the original session creation time or scheduled opening and the
configured interval from the later of the two.

On approval, a legacy unscheduled attempt gets a fresh creation anchor. For a legacy
scheduled attempt the server checks the original deadline and stores it before approval
changes the creation timestamp. A late approval cannot extend a stored window. An explicit
reschedule persists the new dates. Conversion rounds fractional legacy instants up to a
whole second to avoid opening early.

**Time zones.** Store UTC instants and the chosen IANA zone. Send each local date with
its own valid offset. For example, in `Europe/Brussels`, seven days from 25 March 2027 at
09:00 UTC+01:00 ends on 1 April at 10:00 UTC+02:00. A fixed 09:00 cutoff that day allows
167 hours. From 28 October at 09:00 UTC+02:00 to 4 November at 09:00 UTC+01:00 the fixed
interval is 169 hours. The zone's clock change never alters a running exam's duration.

### BackgroundJobConfiguration

Editors can request a polling interval of 1–60 seconds and a batch size of 1–100 jobs.
Restart the Worker or combined All process for these changes to take effect. Check
[worker activation](APPLICATION-SETTINGS.md#worker-activation) before declaring success.

| Key                       | Description                               | Default |
| ------------------------- | ----------------------------------------- | ------- |
| `PollingIntervalSeconds`  | How often to poll for new jobs            | `5`     |
| `LockDurationMinutes`     | How long a job is locked while processing | `5`     |
| `MaxAttempts`             | Maximum retry attempts for failed jobs    | `3`     |
| `BatchSize`               | Maximum jobs processed per cycle          | `10`    |
| `StartupDelaySeconds`     | Delay before job processing starts        | `10`    |
| `EnableCleanup`           | Enable automatic cleanup of old jobs      | `true`  |
| `CleanupIntervalHours`    | How often cleanup runs                    | `24`    |
| `RetainCompletedJobsDays` | Days to keep completed jobs               | `7`     |
| `RetainFailedJobsDays`    | Days to keep failed jobs                  | `30`    |

**Diagnostics.** `Logging:LogLevel` controls the volume of approved API and Worker
events. Even at `Trace`, the application restricts diagnostic fields and uses fixed
failure codes. No feature switch disables this protection. Limit log access to
authorized operators. Job cleanup and audit retention settings do not govern
external logs, traces or backups. See the [operator guide](OPERATIONAL-DIAGNOSTICS.md).

**Invitation jobs.** A scheduled send can precede opening. The worker waits until both
the job and the planned dispatch are due. An early claim is deferred without consuming a
retry. A missed send becomes eligible after approval while the start window remains valid.
Disabling automation still permits an explicitly authorized manual request. A manual request
cannot bypass a future planned dispatch or the exclusive deadline.

The worker reloads the attempt and checks the claim, credential, schedule revision, approval,
delivery state and deadline before handing mail to the provider. A stale or cancelled job
cannot authorize a send. A legacy job without explicit intent requires a legacy attempt
with automatic invitations enabled. Review any unsent exceptions before issuing a new
manual request. Rescheduling updates pending work, preserves manual intent and leaves
delivered links valid. See [invitation data](PRIVACY.md#exam-schedules-and-invitations).

**Result and report jobs.** A result delivery intent binds one completion to
either a score or a full review. The worker checks the lease, recipient, consent,
eligibility and content again before dispatch. Score-only mail uses the saved
result without fetching the key or attaching a PDF. Full review mail requires
complete official questions and includes localized PDFs. A replaced completion
cannot inherit queued work even when its grade is identical.

If a settings read fails while a result can still commit, a version 3 planning
job preserves the obligation to plan automatic delivery. It cannot dispatch email.
Drain these jobs before [rolling back](APPLICATION-SETTINGS.md#recovery).

At processing time the worker can convert a verifiable legacy job for an adopted,
unsent completion with automation enabled into a delivery for the released scope.
It checks the saved completion and grade, skips work already covered and rejects
unverifiable payloads. Old jobs never authorize a review. Reconcile exceptions
using the [cutover procedure](DEPLOYMENT.md#result-publication-cutover).

One withheld score on a selected completed attempt blocks the whole emailed
report. Verify all rows before queueing and again before each recipient. Changed
results invalidate the old report. Regenerate it from current authorized data.
PDF and spreadsheet reports omit the answer key even after review release.
Verified [personal-data exports](SECURITY.md#export-follow-up) follow a separate process.

### AuditLogConfiguration

| Key                    | Description                                    | Default |
| ---------------------- | ---------------------------------------------- | ------- |
| `EnableCleanup`        | Enable automatic redaction and archiving of old audit events | `true`  |
| `CleanupIntervalHours` | How often cleanup runs                         | `24`    |
| `RetentionDays`        | Older events have known personal-data fields and actor name/email redacted, then are archived; remaining accountability details are retained. Accepted range: 1–90 days | `90` |

### GraphQlLimitsConfiguration

Protects `/graphql` from abuse. The participant test-taking flow is reachable without signing
in, so the endpoint cannot rely on authorization alone.

| Key                      | Description                                                    | Default |
| ------------------------ | -------------------------------------------------------------- | ------- |
| `EnforceCostLimits`      | Reject queries whose analysed cost exceeds the limits below    | `true`  |
| `MaxFieldCost`           | Maximum analysed field cost per operation                      | `20000` |
| `MaxTypeCost`            | Maximum analysed type cost per operation                       | `5000`  |
| `MaxExecutionDepth`      | Maximum selection depth per operation (introspection excluded) | `15`    |
| `AllowIntrospection`     | Serve schema introspection outside Development                 | `false` |
| `EnableRateLimiting`     | Apply the per-address rate limiter to `/graphql`               | `true`  |
| `RateLimitPermitLimit`   | Requests allowed per address within the window                 | `300`   |
| `RateLimitWindowSeconds` | Length of the rate limit window, in seconds                    | `60`    |
| `RateLimitQueueLimit`    | Requests queued once the limit is reached, instead of rejected | `20`    |

#### Tuning the cost limits

The defaults were measured against this schema, not guessed. For reference:

| Operation                                         | Field cost | Type cost |
| ------------------------------------------------- | ---------- | --------- |
| `GetRefTests` (100 per page, filtered and sorted) | 3,667      | 303       |
| `GetAuditLogs` (100 per page)                     | 1,122      | 203       |
| `GetRefTestById` including questions and answers  | 43         | 5         |
| `GetRefTestByToken` (participant)                 | small      | 2         |

Filter and sort arguments dominate field cost, and they are charged from the query document,
so passing filters as variables costs the same as omitting them. If a legitimate query starts
being rejected, the error carries the measured cost (`extensions.fieldCost` /
`extensions.typeCost`) — raise the matching limit to just above it rather than disabling
`EnforceCostLimits`.

#### Rate limiting behind a proxy

The limiter partitions on the resolved client address. `UseForwardedHeaders` processes
`X-Forwarded-For` and `X-Forwarded-Proto` only from the explicitly configured trusted proxy
addresses and networks below. For `X-Forwarded-For`, the resolver uses the resulting
`RemoteIpAddress` at its configured position and never the raw header value. An earlier valid
custom header can take precedence, but a later custom header cannot override a resolved address.
Other headers selected by
`TrustedClientIpHeaders` are considered only when the original transport peer (captured before
forwarded-header middleware runs) matches `KnownProxies` or `KnownNetworks`, and only a single
valid IP address is accepted. The trusted ingress must overwrite each configured custom header
rather than append to or preserve client-supplied values. Missing, malformed, or list-valued custom
headers fall back to the resolved remote address. If the deployment already rate limits at the
edge, set `EnableRateLimiting` to `false`.

### ForwardedHeadersConfiguration

Controls which reverse proxies may supply the client address used by the rate limiter. Forwarded
headers from any other source are ignored.

| Key             | Description                                                  | Default |
| --------------- | ------------------------------------------------------------ | ------- |
| `ForwardLimit`  | Number of trusted proxy hops to process                      | `1`     |
| `TrustedClientIpHeaders` | Ordered client-IP headers; `X-Forwarded-For` uses the resolved remote address, while other raw headers require one valid IP from a known ingress | `[]` |
| `KnownProxies`  | Exact proxy IP addresses allowed to supply forwarded headers | `[]`    |
| `KnownNetworks` | CIDR networks allowed to supply forwarded headers            | `[]`    |
| `AllowUnsafeRateLimitingWithoutTrustedForwarders` | Permit GraphQL rate limiting without known proxies/networks outside development (not recommended); does not trust raw client-IP headers | `false` |

Configure the actual ingress addresses per environment. Leaving both allow-lists empty is the safe
default for direct/local access; it does not trust arbitrary `X-Forwarded-For` headers. When
GraphQL rate limiting is enabled, non-development environments fail fast unless at least one trusted
proxy address/network is configured (`KnownProxies` or `KnownNetworks`) or
`AllowUnsafeRateLimitingWithoutTrustedForwarders` is explicitly set to `true`.

**Compatibility migration:** header-only configurations are rejected at startup, even when GraphQL
rate limiting is disabled. If a platform-specific header such as `X-Azure-ClientIP` is needed,
configure `KnownProxies` or `KnownNetworks` with the actual immediate ingress peer address/CIDR;
do not guess these values. Otherwise remove the raw header configuration and rely on the remote
address after trusted `X-Forwarded-For` processing. The unsafe-rate-limiting override does not make
header-only configuration valid. Verify ingress addresses with the deployment operator before
rollout; this repository does not assume production ingress or CIDRs.

## Managing Migrations

Each provider has its own migrations project. Migrations must be generated separately per provider because the DDL (identity columns, data types, etc.) differs between databases.

### Adding migrations

When setting up a new provider for the first time, generate its initial migration. The EF CLI uses the startup project's DI to resolve the `DbContext`, so you must override both `DatabaseProvider` **and** the connection string to match the target provider — environment variables override user secrets and `appsettings.json`.

**SQL Server** (default — no env vars needed if user secrets already hold a SQL Server connection string):

```bash
dotnet ef migrations add Initial \
  --project RefTestManagement.Migrations.SqlServer \
  --startup-project RefTestManagement.Api
```

**PostgreSQL:**

```bash
DatabaseProvider=PostgreSQL \
ConnectionStrings__RefTestManagement="Host=localhost;Database=RefTestManagement;Username=postgres;Password=postgres" \
dotnet ef migrations add Initial \
  --project RefTestManagement.Migrations.PostgreSQL \
  --startup-project RefTestManagement.Api
```

**SQLite:**

```bash
DatabaseProvider=SQLite \
ConnectionStrings__RefTestManagement="Data Source=RefTestManagement.db" \
dotnet ef migrations add Initial \
  --project RefTestManagement.Migrations.SQLite \
  --startup-project RefTestManagement.Api
```

**MySQL:**

```bash
DatabaseProvider=MySQL \
ConnectionStrings__RefTestManagement="Server=localhost;Database=RefTestManagement;User=root;Password=root;" \
dotnet ef migrations add Initial \
  --project RefTestManagement.Migrations.MySQL \
  --startup-project RefTestManagement.Api
```

> `ConnectionStrings__RefTestManagement` uses double underscores (`__`) because that is how .NET maps environment variables to nested configuration keys (`ConnectionStrings:RefTestManagement`).

### Applying migrations

Split deployments run the one-shot Worker command before updating the API and
Worker apps. The default `Hosting:Mode=All` applies pending migrations on startup
and needs schema-change permissions. For the [diagnostic cutover](DEPLOYMENT.md#diagnostic-cutover)
in either topology, stop all writers, prevent automatic restarts and run the
command from the matching Worker package before starting any host.

```bash
dotnet RefTestManagement.Worker.dll --migrate
```

The command registers only the database and audit dependencies needed for migrations; it does not
start background pollers or require Redis. Give this migration job database schema-change
permissions separately from the runtime API/Worker identities. `Hosting:Mode=Api` does not apply
migrations automatically.

The Azure App Service release workflow deploys the application without a separate
migration job. Arrange the Worker command in an authorized operator environment
before deploying #938 and for every split deployment. Use the application's database
provider and connection string. Keep the connection string out of command text,
logs and source control.

For disposable local schema work only, the EF command below applies pending
migrations, including irreversible data changes. Use the Worker command above
for application initialization and release rehearsals.

```bash
DatabaseProvider=PostgreSQL \
ConnectionStrings__RefTestManagement="Host=localhost;Database=RefTestManagement;Username=postgres;Password=postgres" \
dotnet ef database update \
  --project RefTestManagement.Migrations.PostgreSQL \
  --startup-project RefTestManagement.Api
```

### Listing applied migrations

```bash
# SQL Server (no env vars needed if user secrets are set)
dotnet ef migrations list \
  --project RefTestManagement.Migrations.SqlServer \
  --startup-project RefTestManagement.Api

# Other providers — add the same env var pair as shown above
```

### Job diagnostic migration

On all four providers, `NormalizeJobDiagnostics` follows `AddPrivacyNoticeEditions`.
It replaces every non-null `Jobs.ErrorMessage` using structured job facts alone.
Ambiguous rows receive `LEGACY_REVIEW`. The update preserves nulls, versions,
attempts, schedules, holds, payloads and receipts. A downgrade cannot recover
the original text.

Follow the [operator guide](OPERATIONAL-DIAGNOSTICS.md) to check the count for the
selected provider after migration and on every isolated restore. A current migration
history can coexist with invalid diagnostics. Keep delivery blocked until the
[cutover checks](DEPLOYMENT.md#diagnostic-cutover) pass.

### Shared mailbox verification migration

`AddMailboxReviewRequirements` is required on SQL Server, PostgreSQL, SQLite and MySQL.
It adds a unique binary lookup for each active review, a reason, UTC review dates and
a concurrency version. Existing export requests and withdrawal targets can retain a
private interruption. A withdrawal now distinguishes a directly authorized exam from
mailbox authority. Pre-upgrade targets have unknown authority.

**Use the application migration path even after applying the schema.** In split hosting,
run the [Worker migration command](#applying-migrations) while old consumers are stopped.
The `All` host runs the same initialization followed by background processing. Use
the one-shot command and an API-only review window first whenever outstanding
concerns need private reconciliation, even for an eventual combined deployment.
A direct EF database update alone leaves startup blocked. No additional application
setting, key, scheduled job or feature switch is required.

Reconciliation reads bounded pages of retained records, including legacy exams without
lookup keys. It uses application normalization to compare addresses. It holds conflicts,
unknown active withdrawal origins and unresolved combinations involving protected retry
entries. A single uncontested retry stays eligible for verified withdrawal during its
original window. A retained retry with no usable key requires private investigation.
The migration leaves one system audit event named `MailboxReviewReconciled` after the
last page, including for an empty database. It contains no mailbox data. The API and
Worker check that receipt and the mapped schema before accepting traffic or work.
If interrupted, fix the cause and repeat the migration with writers stopped. Never
insert a receipt manually. Check the [cutover procedure](DEPLOYMENT.md#shared-mailbox-verification-cutover)
before opening self-service.

The daily retention service reports how many active requirements reached their review
instant, how many are overdue, how many it removed and how many checks failed. The
deadline is 12 calendar months after creation or a documented renewal, in UTC.
It is independent of challenge expiry, retry cleanup, membership expiry and exam
retention. A failed or overdue check keeps protection in place.

### Participant groups migration

Back up the configured database and rehearse a restore in isolation. Apply
the matching provider's `AddParticipantGroups` after `AddRefTestTemplates`.
The migration creates two empty tables, `ParticipantGroups` and
`ParticipantGroupMembers`. Each member belongs to one group. Indexes support
unique active group names, browsing, mailbox matching and expiry. The migration
leaves exams, session entries, retries, templates, settings, audit history and
queued jobs intact. It never builds a contact list from those records.

Leave `Features__ManageParticipantGroups` and `Features__ImportParticipantGroups`
unset on a clean installation to keep both controls disabled. On upgrade check
the effective values, saved overrides and deployment locks on all hosts. Follow
the [challenge cutover and staged rollout](DEPLOYMENT.md#participant-group-rollout)
before storing contacts. For [application recovery](DEPLOYMENT.md#participant-group-rollback), leave the
schema in place and keep those paths running while contacts or related
privacy requests remain. Downgrading to `AddRefTestTemplates` **drops both
tables and all reusable contacts**. Reapplying creates empty tables. Rehearse
this destructive step only on a disposable copy.

### Shared RefTest templates migration

Back up the configured database and rehearse restoring it before upgrading.
Apply the matching provider's `AddRefTestTemplates` after
`AddFeatureDeliveryControls`. This adds an empty `RefTestTemplates` table,
an active name uniqueness constraint and a browsing index. No exam, roster,
job or settings rows are copied into it. Retiring a template frees its name
without changing any previously created exam.

The [shared library](REFTEST-TEMPLATES.md) starts disabled. Leave
`Features__Templates` unset for the upgrade. The API and Worker share the
switch and locks. Complete the [rollout checklist](DEPLOYMENT.md#shared-template-rollout)
before enabling the library.

For [application rollback](DEPLOYMENT.md#shared-template-rollback), leave the
additive table in place. Downgrading the database to `AddFeatureDeliveryControls`
**drops all saved templates**, including retired ones. From the current schema
it also drops both participant group tables. Reapplying the migrations creates
empty libraries. Follow the [participant group rollback procedure](DEPLOYMENT.md#participant-group-rollback)
and keep the live schema intact. For recovery, restore a verified backup in
isolation and reconcile subsequent changes before recovering any records.
Keep withdrawn and expired contacts erased.

### Feature delivery controls migration

Apply the configured provider's `AddFeatureDeliveryControls` after
`AddApplicationSettings`. Back up the database and verify restoration first. Stop
settings edits and report intake, drain current requests and quiesce optional
senders while upgrading. Coordinate all API and Worker instances before allowing
new overrides or jobs. Older versions can reject new IDs or ignore pauses.

The existing settings row retains format 1 with an 8,192-character payload limit.
`LastReportPauseRevision` starts at zero. Each committed transition from enabled
to paused staff report dispatch records its revision in the same transaction as
the overrides and audit event. Earlier unsent reports require a fresh selection
even if dispatch resumed before the next worker poll. Resuming, changing other
settings or failing an edit cannot undo that boundary.

For a deployment-only pause, keep report intake and handoff stopped until every
host has matching configuration and invalidation of pending requests is complete.
Verify that old producers have drained before unlocking. Confirm that existing
jobs retain their due times, statuses and attempts, with neutral delivery state.
The migration adds a hold time, disposition and protected recipient key to jobs.
`MailDispatchReceipts` stores opaque per-job slots with a unique job and slot pair.
Deleting the job removes its receipts. Preserve the shared protection key ring.
Use the [cutover and recovery procedure](DEPLOYMENT.md#feature-toggle-cutover)
to verify ordinary overrides, queues and report invalidation on all hosts.
Reconcile partial and uncertain sends on compatible code before rollback.
Preserve the additive schema. Test downgrades only on disposable copies with no
active deliveries, no new IDs and a payload within the old 4,000-character limit.

### Scoring policy migration

Apply `AddRefTestScoring` after `AddExamScheduling` for the chosen provider. The three
nullable columns on RefTests store the immutable policy, recorded verdict and completion
identifier. Session defaults use the existing settings JSON. The schema migration alone
does not assign rules or change historical scores.

For an existing installation, pause new starts and staff changes. Keep submissions,
extensions and expiration processing available until active exams finish under the old
release. Stop all writers, verify the backup and reconcile the six effective
`ScoreConfiguration` settings across hosts. Supply them explicitly to the migration worker,
including every zero and false value. With the verified provider and connection configured,
run the following once while the application is offline.

```text
dotnet run --project RefTestManagement.Worker -- --migrate --initialize-scoring
```

The initializer adopts rules for outstanding attempts and future session entries only.
A completed historical score has no recorded verdict. A normal startup checks readiness
without filling gaps from host defaults. A fresh, empty installation needs only the ordinary
migration. Never drop live policy columns to recover from an interrupted upgrade.

The initializer refuses eligible running attempts and conflicting session rules. It
skips anonymized attempts and inactive roster entries. Rerunning it with the same
verified settings after successful adoption leaves existing policies intact.
Complete [publication initialization](#result-publication-migration) before startup.
An adopted completed attempt retains its score and cannot be reset.
Follow the [scoring cutover and recovery procedure](DEPLOYMENT.md#scoring-cutover)
before reopening traffic, including on combined hosts that apply schema migrations
automatically.

### Result publication migration

Apply the provider's `AddResultPublication` after `AddRefTestScoring`. For an existing
store, complete scoring initialization first. Quiesce old API and worker instances and
back up the database before adoption. With the verified provider and connection configured,
run the following against the offline store.

```text
dotnet run --project RefTestManagement.Worker -- --migrate --initialize-publication
```

Both hosts check readiness before serving traffic or processing work. An empty store
needs only schema migration. Initialization can be repeated after interruption. It
preserves frozen settings, completion identities, previous disclosures and delivery
history. It does not send results. The adoption timestamp records the cutover.

Existing eligible scores stay available. Adoption uses the saved completion ID or
a stable key from the attempt and completion time for older grades. It creates no
historical verdict. Only at adoption can a prior full delivery preserve the review.
The recorded times must satisfy `StartedAt <= CompletedAt <= ResultsSentAt <= nowUtc`.
Missing delivery evidence leaves the review manual. Inconsistent delivery stamps
also set `PublicationNeedsReview` and suppress automatic mail. Reconcile before
resending. After adoption, delivery timestamps cannot grant access.

An older sitting can therefore contain released reviews, manual holds and unfinished
attempts that use the [new defaults](#result-publication). New entries and retries
inherit the adopted sitting defaults. Keep old instances stopped because they can
bypass holds. Never downgrade a database that has recorded releases. Follow the
[publication cutover](DEPLOYMENT.md#result-publication-cutover) for checks and recovery.

### Exam scheduling migration

Apply the provider's `AddExamScheduling` after `AddExamSessions`. The migration retains
`RefTests.ScheduledAt` as the opening and adds six nullable columns for the cutoff, invitation
time and mode, time zone, relative validity in seconds and schedule revision. The index on
status, anonymization and cutoff supports pending expiry. No backfill is required. Existing
session settings JSON can omit the schedule and its revision. A schedule change replaces the
shared settings snapshot without changing the question draw or resetting the seven-day entry
recovery period.

Use `ExamSchedulePersistenceTests` with the disposable provider setup in
[Exam sessions migration](#exam-sessions-migration). Verify that the upgrade preserves existing
statuses, invitation links and results. Rehearse downgrade only on a disposable copy. It drops
the new columns. Once stored schedules exist, pause writes and dispatch and fix forward.
Deploy the scheduling changes together with their compatible API and worker. Follow the
[rollout and rollback checklist](DEPLOYMENT.md#exam-scheduling-rollout) before allowing
either service to process production requests or jobs.

### Exam sessions migration

`AddExamSessions` follows `AddDataProtectionKeys` in the SQL Server, PostgreSQL, SQLite and MySQL
migration projects. Use the migration built for the configured provider. It adds
`ExamSessions`, `ExamSessionEntries` and `ExamSessionSubmissions`, plus a nullable
`RefTests.ExamSessionEntryId`. Existing RefTests keep a null link even when they share a title.
Each linked entry can have one attempt. On SQL Server a filtered unique index excludes null links.
No new application setting or participant account is required.

1. Check the target provider and database. For an empty installation apply the full migration
   chain to the new database. No import or backfill is needed. For a populated installation,
   back up the database and rehearse a restore and upgrade on a disposable copy first. Allow
   for SQLite to rebuild `RefTests` when applying the foreign key.
2. Apply the migration using the deployment procedure above. Verify the migration history,
   unchanged legacy row count, null links on existing RefTests and the unique entry index.
3. Keep session traffic paused while upgrading the API and worker together. Drain older
   writers before allowing linked attempts. They cannot maintain the roster lock or the
   entry's privacy state. Check that the upgraded processes use the same database, Data
   Protection key ring and application name. Retain the keys needed for outstanding checks.
4. Verify the [background service topology](#hosting-mode-and-shared-state). In split mode
   the Worker runs permission synchronization and `PrivacyWithdrawalCleanupService`. An
   API running alone in `Api` mode runs neither. Check for cleanup failures and a backlog
   of expired entries. [Cleanup frequency](#privacychallengeconfiguration) affects physical
   removal only. Eligibility ends seven days after original confirmation regardless of
   worker availability.
5. Verify the five [session permissions](SECURITY.md#reftests) in the configured provider
   and confirm the intended [staff access](SECURITY.md#route-guards), including existing
   wildcard grants. Startup synchronization registers permissions for assignment. Check
   effective grants separately. Deploy the matching UI once the API exposes the new
   operations, then enable staff access.

**Rollback.** Before the first session is written, retain the additive schema and use
only binaries that preserve the [diagnostic safeguards](DEPLOYMENT.md#diagnostic-cutover).
Once there is session data, stop affected writes and workers, preserve the database
and pending jobs, and correct the deployment before resuming.
Downgrading to `AddDataProtectionKeys` discards session membership, settings
and replay receipts. Rehearse that downgrade only on disposable databases.

**Verification.** `ExamSessionPersistenceTests` exercises creation, downgrade, upgrade of
populated data and repeat application. It runs on in-memory SQLite by default. For a disposable
server, set `RTM895_TEST_PROVIDER` to `SqlServer`, `PostgreSQL` or `MySQL`, `RTM895_TEST_PORT`
to the container's loopback port and `RTM895_TEST_PASSWORD` to its temporary alphanumeric
administrator password in the test process environment. The test creates a uniquely named
database using the container's default administrator. Discard the container and its temporary
storage after the test. Never point it at a shared instance.

For a release rehearsal, use synthetic records, test authorization and captured local jobs.
Verify that an old invitation still works and that an existing report keeps its totals.
Create two sessions for one title and check each roster by ID. Test pending approval,
retry after first start and a failed entry past its deadline. Confirm cleanup removes
the temporary values and a restricted reader receives no results. Keep real delivery
and external permission synchronization disabled during these checks.

## Using User Secrets

The loopback example requires Development with the Local provider. Use the actual local
HTTPS port for both declarations. For other environments, follow [EmailTrust](#emailtrust)
and provision each host independently.

```bash
cd RefTestManagement.Api

dotnet user-secrets set "ConnectionStrings:RefTestManagement" "Server=localhost;Database=RefTestManagement;Trusted_Connection=True;TrustServerCertificate=True;"
dotnet user-secrets set "Identity:Auth0:Domain" "your-tenant.auth0.com"
dotnet user-secrets set "Identity:Auth0:ClientId" "your-client-id"
dotnet user-secrets set "Identity:Auth0:ClientSecret" "your-client-secret"
dotnet user-secrets set "Identity:Auth0:Audience" "your-api-identifier"
dotnet user-secrets set "Identity:Auth0:ManagementClientId" "your-m2m-client-id"
dotnet user-secrets set "Identity:Auth0:ManagementClientSecret" "your-m2m-client-secret"
dotnet user-secrets set "EmailTrust:ApplicationOrigin" "https://localhost:7039"
dotnet user-secrets set "EmailConfiguration:BaseUrl" "https://localhost:7039"
dotnet user-secrets set "EmailConfiguration:BrevoApiKey" "your-brevo-api-key"
```

Auth0 settings live under `Identity:Auth0`. Secrets under a top-level `Auth0:*` path are not read.

To use Keycloak, set `Identity:Provider` to `Keycloak` and configure `Identity:Keycloak:*`
(see [KEYCLOAK.md](KEYCLOAK.md) for clients, roles, and the clean-slate switch):

```bash
dotnet user-secrets set "Identity:Provider" "Keycloak"
dotnet user-secrets set "Identity:Keycloak:Authority" "https://login.referees-handballbelgium.be/realms/referees-handballbelgium-beta"
dotnet user-secrets set "Identity:Keycloak:ClientId" "reftest-beta"
dotnet user-secrets set "Identity:Keycloak:ClientSecret" "your-client-secret"
dotnet user-secrets set "Identity:Keycloak:Audience" "reftest-api"
dotnet user-secrets set "Identity:Keycloak:AdminClientId" "reftest-management-admin"
dotnet user-secrets set "Identity:Keycloak:AdminClientSecret" "your-admin-client-secret"
```

Any key from the sections above can be set the same way, using `:` to nest sections and array indices (e.g. `LanguageConfiguration:EnabledLanguages:0`).

## Release Credentials

The release workflows push to protected branches and create GitHub releases with a short-lived
GitHub App installation token. They are **App-only**: each release job fails before checkout if
either required App credential is missing, and there is no personal-access-token fallback.

1. Create a GitHub App in the organisation. Grant it only **Contents: Read and write**, **Issues:
   Read and write**, and **Pull requests: Read and write**; it does not need to be public. The
   workflows request only Contents for branch promotion/synchronization and request the additional
   Issues/Pull requests permissions for semantic-release.
2. Install the app on `handballbelgium-referees/ref-test-management`.
3. Generate a private key for the app and download the `.pem`.
4. Add the app to the branch protection bypass list for `main` and `release`.
5. In the repository settings add:
   - a **secret** `RELEASE_APP_CLIENT_ID` holding the app's numeric Client ID;
   - a **secret** `RELEASE_APP_PRIVATE_KEY` holding the full contents of the `.pem`.

Do not create a `GH_PAT` repository secret or a personal access token for releases. Preserve the App's least-privilege permissions and keep the
workflow action references SHA-pinned.
