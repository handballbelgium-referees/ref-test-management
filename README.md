<p align="center">
  <img src="RefTestManagement.Ui/public/RefTest-logo.svg" alt="RefTest Logo" width="150">
</p>

# RefTest Management Platform

A web application for creating, distributing, and taking IHF (International Handball Federation) RefTests for Handball Belgium referees. Administrators create tests, manage participants, and automate invitations/results; referees get a timed, multilingual, self-contained test-taking experience.

<p>
  <a href="https://github.com/handballbelgium-referees/ref-test-management/releases/latest"><img src="badges/release.png" alt="Latest Release" height="20"></a>
  <a href="https://github.com/handballbelgium-referees/ref-test-management/releases"><img src="badges/pre-release.png" alt="Latest Pre-Release" height="20"></a>
  <a href="https://github.com/semantic-release/semantic-release"><img src="https://img.shields.io/badge/%20%20%F0%9F%93%A6%F0%9F%9A%80-semantic--release-e10079.svg" alt="semantic-release"></a>
</p>

## Table of Contents

- [Features](#features)
- [Running an exam session](#running-an-exam-session)
- [Scheduling an exam](#scheduling-an-exam)
- [Scoring and results](#scoring-and-results)
- [Publishing results](#publishing-results)
- [Application settings](#application-settings)
- [Tech Stack](#tech-stack)
- [Architecture](#architecture)
- [Getting Started](#getting-started)
- [Background Services](#background-services)
- [Development Workflow](#development-workflow)
- [Deployment](#deployment)
- [Versioning](#versioning)
- [Documentation](#documentation)
- [License](#license)

## Features

### RefTest Lifecycle & Creation

- Create multiple RefTests at once, pulling questions from an external IHF question bank
- Group individual RefTests into an [exam session](#running-an-exam-session) with a reviewed roster and consolidated results
- Reuse a [shared RefTest template](docs/REFTEST-TEMPLATES.md) in either creator and review the new draft before confirmation
- Maintain [reusable participant groups](docs/PARTICIPANT-GROUPS.md) and select contacts for new exams with separate staff controls
- Optional randomized answer order per test, configurable time limits with auto-submit
- Scoring rules fixed at creation, with a recorded pass mark and verdict for each graded exam
- Separate release settings for scores and correct answers
- PDF result reports (QuestPDF) and staff reports with PDF, Excel (ClosedXML) or both

### Approval Workflow

- Optional pre-activation review: tests created by users without `ref-tests:approve` land in **Pending Approval**
- Approvers are resolved dynamically from the active provider (Auth0 Management API or Keycloak Admin API) and notified by email
- Bulk approve/reject (rejection requires a reason) from the list view; rejected tests can be re-approved later

### Update, Reset & Revive

- Status-aware update rules — Pending/InProgress/Completed/Expired each allow different edits
- Soft or hard reset for eligible unpublished attempts. Create a fresh RefTest after publication.
- Revive expired tests with automatic token regeneration and invitation resend

### Email Automation

- Background jobs prepare email and attachments. Uncertain result deliveries require reconciliation before a retry.
- Multilingual templates (English, Dutch, French, German) for invitations, results, reports, and approval notifications
- `ResultsSentAt` tracks provider acceptance. Participants can see published results even when email is off.

### Real-Time Updates

- Admin RefTest subscriptions (Server-Sent Events) update normalized records and reconcile cache-only changes only when list membership, order, and cursor boundaries remain valid. Events that may change membership or order invalidate affected cached connections (and counts when membership may change) and refresh active list/count queries; inactive entries are invalidated so later visits cannot reuse stale edges or totals. The server supplies authoritative edges and cursors after those changes.
  Approval events carry both statuses and the resulting `createdAt`; reset events carry their reset type and invitation-sent state, while reset and revive events carry their resulting status and `createdAt`. Completed answer IDs are sent only on the `ViewDetail` subscription; the global `ViewList` feed is sanitized. Created events include `createdAt` but no connection-specific cursor, so the client never fabricates an edge or cursor and relies on refreshed queries for the authoritative list and counts.
  Participant time-extension notifications use a separate taking-flow subscription and do not update the admin Apollo cache.

### Authentication & Permissions

- Auth0 or Keycloak OIDC (browser) + JWT Bearer (API), with task-based permissions on operations and protected fields
- `superadmin` bypass and `namespace:*` wildcards; OR-semantics via a dynamic `anyof:` policy provider
- Permissions are auto-synced on startup, so nothing needs manual registration: to the Auth0 API resource (Auth0) or as client roles on the API client (Keycloak)
- Full reference: [docs/SECURITY.md](docs/SECURITY.md)

### Privacy & GDPR

- Participants must accept the current, versioned privacy notice before starting a test
- Self-service consent withdrawal at any status with an invitation token, or through an account-free request verified by a one-time email link
- Verified self-service personal-data exports are emailed as PDF attachments after one-time
  mailbox confirmation; no login is required
- Consent withdrawal queues anonymization, not hard deletion: identifying data is anonymized after processing succeeds and an anonymized RefTest and audit trail may remain; staff can additionally permanently remove the RefTest row
- Automatic retention enforcement with a configurable retention period
- Full reference: [docs/PRIVACY.md](docs/PRIVACY.md)

### Audit Log

- Every meaningful RefTest change raises a typed domain event, recorded in an append-oriented audit log
- Privacy erasure and retention cleanup redact known personal-data fields in event
  payloads. Erasure also redacts participant actor identity on applicable events; after
  the configured retention period, cleanup redacts actor name/email and archives records
  without deleting the remaining accountability details.
- Viewable in the admin UI behind the `audit-logs:view` permission

### Internationalization

- Full UI, email, and PDF translations in English, Dutch, French, and German
- [Enabled languages](#application-settings) apply on the next app load. Language preference stays in browser `localStorage`.

### User Experience

- Signal-based state management, standalone components, and multilingual participant/staff UX
- Responsive card/table layouts, non-intrusive banner notifications, installable PWA

## Running an exam session

Use **Create session** for a sitting with a shared roster. **Create RefTests** still creates
standalone attempts. A title can be reused across sittings. Existing tests and reports keep
their original meaning, and a shared title never adds an older attempt to a session.

In either new creator, authorized staff can choose **Add from groups** to combine
[saved contacts](docs/PARTICIPANT-GROUPS.md#prepare-a-new-roster) with typed or
pasted rows. Resolve overlaps and choose **Apply to draft**. Confirm the exam
separately. Later group changes leave issued rosters and invitations intact.

1. On the home page, select **Create session**. Enter a recognizable
   name without personal details, choose a title and set up to 200 questions, a time limit and
   notifications. A fixed or shared random selection also applies to later additions and
   retries. Random selection per participant draws independently.
2. Enter up to 200 rows per submission and select **Review session**. Check the original
   order, shared email warnings, [exam schedule](#scheduling-an-exam) and approval requirement. People can
   share a mailbox. Use **Back to editing** to correct mistakes or cancel without saving.
   **Confirm and create** saves the sitting. A linked participant's identity is then fixed.
3. Check accepted and failed counts. An accepted row has its own RefTest and may still need
   approval. Approvers use the existing RefTest list to approve or reject attempts. Each participant
   uses an individual invitation link, accepts the privacy notice and starts a separate
   timer without signing in.
4. To find a sitting again, select **Browse sessions** and check the date and short ID. Bookmark
   the staff detail page if needed. **Add participants** is available until the first
   participant successfully starts. That permanently locks additions. Approval, opening
   a link and consent alone leave the roster open. Reset, revival, withdrawal and deletion
   cannot reopen it.
5. Use **Load more sessions** or **Load more participants** to see additional rows. Pull
   down to refresh the directory. On the session page, use **Refresh** and the last update
   time to check progress. The summary covers the whole roster, including rows you have
   yet to load. The roster uses the same table and mobile cards as the RefTest list.
   Entries stay in submission order, with the batch time and row number available for
   retries. Open an individual attempt for details when permitted. A roster lock
   neither ends other timers nor publishes results.

### Recovering a submission

| What happened | What to do |
|---|---|
| Confirmation was interrupted | Use **Retry** on the same review to check the original request. If the browser was closed, check the directory and roster before submitting anything again. |
| The receipt reports failed rows | Find the batch time and row number in the roster. Select **Retry entry**, re-enter the original details from your source list, review and confirm. This also works after reopening the browser and after lock. Successful attempts stay unchanged. |
| A retry is temporarily unavailable | Refresh the roster and check the cooldown and deadline. The seven days run from the original submission. Once expired, a new reviewed row is possible only while additions remain open. |
| A RefTest exists but an email did not arrive | Check approval and delivery in the existing RefTest workflow. Retrying a failed roster entry cannot resend an invitation for an existing test. |

### Reading the totals

The six attempt counts are pending approval, rejected, pending, in progress, completed
and expired. Add **Not created** and **Excluded** to their sum to get the current roster
size. Add removed entries to recover the historical confirmed count. A failed row stays
uncreated after its retry deadline passes. A successful retry moves that row into an
attempt status without increasing the roster size.

Staff with result access see the mean of recorded percentages for eligible completed
attempts. The graded count is the denominator. A recorded zero counts. Missing scores
are omitted. **No graded results** appears when no eligible attempt has a recorded
percentage. Withdrawn and otherwise anonymized entries are excluded from all six
statuses and grading.

See [staff permissions](docs/SECURITY.md#route-guards),
[failed-entry privacy](docs/PRIVACY.md#exam-sessions-and-failed-roster-entries) and
[upgrade and rollback](docs/CONFIGURATION.md#exam-sessions-migration).

## Scheduling an exam

The app, emails, PDF exports and Excel reports show dates and times in Brussels time
(`Europe/Brussels`). Report emails, filenames and PDF headers use the time the report
was queued, even on a retry. The **Started**, **Completed** and **Scheduled** filters
include both selected days in full, even on days when the clocks change.

Use **Exam schedule** in **Create session** or **Create RefTests**. Each sitting has its
own schedule, even when two sittings use the same title.

1. Enter dates and times in Brussels time. Both organizers and
   participants see the Brussels offset for each date, regardless of their device settings.
   If a clock change skips the time, choose another time. If the hour occurs twice, select
   the intended UTC offset.
2. Set **Exam opens**. **Open immediately** uses server time when you confirm. Until then,
   the review shows an estimate. Alternatively, choose a date and time.
3. Set **Start before** to a fixed deadline or choose **Time from opening**. The editor
   starts with the current [application default](#application-settings), initially seven days.
   Each day is 24 elapsed hours, even across a clock change.
   The exam duration controls how long each participant can work once started.
4. Choose when to invite. **As soon as eligible** can send before opening. **At opening**
   waits until the exam opens. **At a scheduled time** accepts a time up to and including
   opening. Turn off **Automatic invitations** to handle delivery manually. All four
   options enforce the same start window.
5. Review the dates, offsets and duration before confirming. If approval is required,
   no invitation goes out before approval. A missed send time becomes due on approval
   while the window is still valid. Approval does not give a new window.

**Example** · In Europe/Brussels, invite on 1 February 2027 at 09:00, open on 11 February
at 09:00 and allow seven days to start. Participants can start from 11 February at 09:00
up to, but excluding, 18 February at 09:00. All three times are UTC+01:00. A 30-minute
exam started at 08:59 on the 18th runs until 09:29, or 09:39 with an approved ten-minute
extension. A second sitting can open on 12 February at 09:00 and close for starts on
19 February at 09:00 without changing the first.

An early visitor sees the times without questions or a running timer. They can use
**Check again** or reopen their original invitation. At opening, they review the privacy
notice, give consent and start without an account. Refreshing a running exam resumes the
same timer, including when no answers have been saved.

### Changing dates and recovering missed starts

- Before anyone starts, use **Reschedule session** on the session detail page. This
  updates the defaults and all eligible attempts across the roster. After the first start,
  open an individual unstarted RefTest to change its dates. The defaults and other attempts
  stay fixed. For a standalone RefTest, always use the individual action.
- Select **Review changes**. Compare the current and proposed schedule and check the affected,
  excluded and already delivered counts. If the data changed, refresh and review again.
  **Notify everyone already invited** after saving. Their links still work and display the
  revised times. The application sends no replacement message for a date change.
- At the start deadline, new starts, approvals and invitations stop immediately. Set a
  future deadline for an eligible attempt, then repeat any outstanding approval. A record
  already marked expired needs **Revive**. A closed window requires a replacement on the
  individual reset or revival, with the appropriate permissions.
- Additions and recovered rows inherit the session's current dates. A closed window blocks
  both without spending a retry. If nobody has started, reschedule the session and retry
  within seven days of the original submission. Once locked, a session whose window has
  closed cannot recover an entry that has no RefTest to reschedule.

See [staff permissions](docs/SECURITY.md#suggested-roles),
[deadlines and legacy settings](docs/CONFIGURATION.md#reftestexpirationconfiguration)
and the [release checklist](docs/DEPLOYMENT.md#exam-scheduling-rollout).

## Scoring and results

Review the pass mark and marking rules before confirming a batch or exam session.
Creators can use the [current scoring defaults](docs/CONFIGURATION.md#scoreconfiguration).
Staff with [scoring permission](docs/SECURITY.md#assigning-scoring-permissions) can
change the pass mark, wrong and missed answer penalties, negative marking and the
penalty for selecting every answer. A correct selection always earns one point.

Confirmation fixes the rules for the exam, including later roster additions and
failed-entry retries. A change to the defaults affects fresh drafts. If the
defaults changed during review, check and confirm the revised rules. If a response
was lost, replay the identical session request with its original request ID. For a
standalone batch, check the RefTest list before creating more tests.

A score of 3 out of 4 passes at 70% or 75% and fails at 80%. The verdict uses the
exact points before rounding. Tables and mobile cards show the score and totals together.
The saved result determines the percentage color. Historical scores with unknown rules use a neutral color.
On a RefTest's detail page, use the information button next to Test Scores to see
the saved pass mark and rules. A historical score with unknown rules keeps its value and has no
verdict. An ungraded attempt has no score. Publishing uses the saved outcome without regrading.

## Publishing results

In **Create RefTests** or **Create session**, check when the score and correct answers
will be available. The **bold** choices are the built-in defaults. An em dash marks a combination
the server rejects. Standalone tests finish independently even when they share questions.

| Scope and score timing | Answers on completion | Answers by staff | Answers at session close |
| --- | --- | --- | --- |
| Standalone, on completion | Both together | **Score first, staff release answers later** | — |
| Standalone, manual | — | Score first or both together | — |
| Standalone, at close | — | — | — |
| Session, on completion | — | Staff release answers after close | **Score first, answers at close** |
| Session, manual | — | Score first or both together after close | Answers once both score and close are recorded |
| Session, at close | — | Score at close, staff release answers later | Both at close |

Confirmation fixes both choices through approval, additions and retries. Only
[authorized creators](docs/SECURITY.md#assigning-publication-permissions) can override
defaults. If defaults change during review, check and confirm the revised choices.
A manual score can be released before a sitting closes. New session reviews always
wait for closure. A manual step stays manual.

### When a session closes

The worker checks the latest of the session's default start deadline and all active
individual deadlines, including overrides. It waits until that instant and until
every running attempt finishes. No-shows do not keep a sitting open indefinitely.
**Earliest possible close** is an estimate. Use the recorded close to verify release.

For example, the default deadline is 14:00 Brussels time. A participant with a 14:15
deadline starts at 14:12 and gets 30 minutes plus a 10-minute extension. If everyone
else has finished, the sitting can close after a submission at 14:46. If the timer
runs out at 14:52, the server waits through the 60-second submission grace and
must finish grading before closing. A failed completion keeps the review pending.

### Releasing a manual result

1. Open **Result publication** on the standalone RefTest or the session detail page.
   For a grouped attempt, use its session. Preview the score, answers or both.
2. Check all pages, including blocked, excluded and previously published counts and
   expected emails. With manual scores and automatic answers at close, publishing a
   score after close also reveals the answers. Review this warning before proceeding.
3. Choose **Confirm publication**. This permanently releases the eligible attempts
   across all pages. Later completions need a new preview. If the preview expires or
   changes, refresh and review again. If the response is lost, retry the same request.

An eligible reschedule, revival or reset can reopen a closed sitting. Check the new
deadline and whether anyone has already seen the key, then acknowledge the warning.
Handle flagged bulk entries individually. Previously published results stay available
while access remains valid. Outstanding reviews wait for the next close. The roster
lock stays in force. Both reset types are blocked once a score is published. Create
a new RefTest to preserve that attempt.

### Returning as a participant

After **Test completed**, check the score and answer review separately. A pending
score carries no verdict. Use **Refresh results** to check again or reopen your
original valid invitation and choose **Open results**, even after the start deadline.
No sign-in is needed. If the browser session expires, use the invitation again. If
the link has been replaced, contact the organizer. Refreshing never restarts the exam.

With automatic email enabled, a released score can arrive first without attachments.
A later review includes the correct answers in localized PDFs. If both become
available before dispatch, one message covers both. Staff can
[email published material](docs/CONFIGURATION.md#result-publication) separately.
An email failure leaves the online result available.

For existing installations, follow the [scoring cutover](docs/DEPLOYMENT.md#scoring-cutover)
and [publication cutover](docs/DEPLOYMENT.md#result-publication-cutover) before reopening exams.

## Application settings

Open **Application settings** from the home page to search the catalog, compare saved
and inherited values and check worker status. A viewer needs `settings:view`. Editors
also need `settings:edit`. Choose **Review changes** and **Apply changes** to save
several settings together. Use **Restore inherited value** to follow deployment
configuration again.

New exams use the current start window, scoring and publication defaults. Confirmed
exams keep their policies. Language menus update on the next app load. Automatic
result delays apply when planning new deliveries. Changes to polling and batch
size need a Worker or combined host restart.

Open **Feature toggles** on the same page to review 48 installation-wide controls.
The original 45 features start enabled. Templates and both participant group controls start off.
Follow the [participant group rollout](docs/DEPLOYMENT.md#participant-group-rollout)
and review [privacy and retention](docs/PRIVACY.md#reusable-participant-groups) before storing contacts.
Follow the [template rollout checklist](docs/DEPLOYMENT.md#shared-template-rollout)
to enable `Features:Templates`. Staff with the [required permissions](docs/SECURITY.md#shared-reftest-templates)
can reuse question choices, invitation preferences and explicit rule overrides in
either creator. Each exam still needs its own roster, schedule and confirmation.
Before confirming a change, check which other
actions depend on it and how queued work will be handled. For example, staff can
stop new exam creation while leaving issued exams, approvals and release available.
Email requests and provider delivery have separate controls. Review the
[mail safeguards](docs/FEATURE-TOGGLES.md#before-pausing-email) before pausing a category.

On a clean installation, Azure environment settings and other deployment defaults
remain in effect until an editor saves an override. An operator can enforce an
inherited value with an explicit lock. Credentials such as the Brevo API key stay
under deployment control. See the [settings guide](docs/APPLICATION-SETTINGS.md)
for the complete matrix, access requirements and recovery steps.

## Tech Stack

### Backend

<!-- versions:backend:start -->

| Technology | Version | Purpose |
| --- | --- | --- |
| **.NET** | 11.0 | Runtime and framework for the Web API |
| **Hot Chocolate** | 16.8.3 | GraphQL server with authorization, data loaders, and filtering |
| **Entity Framework Core** | 11.0.1 | ORM for data access and migrations |
| **ClosedXML** | 0.105.1 | Excel report generation |
| **QuestPDF** | 2026.9.2 | PDF report generation |
| **Database** | – | SQL Server, PostgreSQL, SQLite, or MySQL (selectable via config) |
| **Auth0** | – | OAuth2 / OpenID Connect authentication |
| **Brevo API** | – | Transactional email delivery |

<!-- versions:backend:end -->

### Frontend

<!-- versions:frontend:start -->

| Technology | Version | Purpose |
| --- | --- | --- |
| **Angular** | 22.3.4 | SPA framework with standalone components and signals |
| **TypeScript** | 6.0.3 | Strict type-checking |
| **Apollo Client** | 4.3.12 | GraphQL client with normalized caching |
| **apollo-angular** | 14.2.0 | Angular integration for Apollo Client |
| **ngx-translate** | 18.2.0 | i18n and localization |
| **Tailwind CSS** | 4.3.5 | Utility-first styling |
| **GraphQL Code Generator** | 8.0.0 | Generates TypeScript types from the GraphQL schema |
| **Vitest** | 5.1.2 | Unit testing framework |
| **RxJS** | 7.8.2 | Reactive programming |

<!-- versions:frontend:end -->

> The tables above are kept in sync automatically — see [scripts/sync-readme-versions.mjs](scripts/sync-readme-versions.mjs).

### DevOps & Tooling

GitHub Actions (CI/CD) · semantic-release (automated versioning) · Renovate (dependency updates) · Husky + commitlint (git hooks & conventional commits) · Azure App Service (hosting)

## Architecture

```mermaid
flowchart TB
    subgraph Client["Angular 22 SPA"]
        UI["Standalone components + signals + i18n"]
    end

    subgraph Auth["Identity provider (Auth0 or Keycloak)"]
        A0["Auth0: OIDC login + RBAC + Management API"]
        KC["Keycloak: OIDC login + client roles"]
    end

    subgraph Api["RefTestManagement.Api (.NET 11)"]
        GQL["Hot Chocolate GraphQL server"]
        BG["Background services in All mode"]
    end

    subgraph Worker["RefTestManagement.Worker (.NET 11)"]
        WorkerBG["Background services in Worker mode"]
    end

    subgraph Layers["Backend layers (arrows = project references)"]
        Infrastructure["Infrastructure"]
        Hosting["Hosting"]
        AzureHosting["Hosting.Azure"]
        Application["Application"]
        Domain["Domain"]
        AuditLog["AuditLog"]
        Migrations["Migrations.*"]
        Security["Security"]
        Auth0Proj["Auth0 client"]
        KeycloakProj["Keycloak client"]
    end

    subgraph External["External services"]
        DB[("SQL Server / PostgreSQL / SQLite / MySQL")]
        Brevo["Brevo email API"]
        IHF["IHF Rules Questions (GraphQL)"]
        PDF["QuestPDF / ClosedXML"]
    end

    UI -->|"GraphQL over HTTP/SSE"| GQL
    UI -->|"OIDC login / cookie session"| A0
    UI -.->|"OIDC login (when Keycloak selected)"| KC
    Api --> Infrastructure
    Api --> Hosting
    Worker --> Hosting
    Api --> AzureHosting
    Worker --> AzureHosting
    AzureHosting --> Hosting
    Hosting --> Migrations
    Hosting --> Infrastructure
    Hosting --> Application
    Hosting --> AuditLog
    Hosting --> Auth0Proj
    Hosting --> KeycloakProj
    Hosting --> Security
    Api --> Security
    Api --> Auth0Proj
    Api --> AuditLog
    Migrations --> Infrastructure
    Infrastructure --> Application
    Infrastructure --> AuditLog
    Application --> Domain
    AuditLog --> Domain
    Auth0Proj --> Security
    KeycloakProj --> Security
    Infrastructure -.->|"StrawberryShake client"| IHF
    Infrastructure -.-> DB
    Infrastructure -.-> Brevo
    Infrastructure -.-> PDF
    Auth0Proj -.->|"Management API"| A0
    KeycloakProj -.->|"Admin API"| KC
```

| Project                            | Role                                                                                            |
| ---------------------------------- | ----------------------------------------------------------------------------------------------- |
| `RefTestManagement.Api`            | ASP.NET Core GraphQL API and composition root; hosts background services in combined (`All`) mode |
| `RefTestManagement.Worker`         | Background-service entry point for split API/Worker deployments and one-shot migrations          |
| `RefTestManagement.Hosting`        | Shared process composition, `IHostingProviderAdapter` contract, hosting modes, database and state registration |
| `RefTestManagement.Hosting.Azure`  | Azure Key Vault Data Protection and managed-identity Redis adapter implementation                  |
| `RefTestManagement.Application`    | Use-case handlers, ports, configuration models and job payloads (see ADR 0001)                  |
| `RefTestManagement.Domain`         | Core entities (`RefTest`, `RefTestTitle`, `Job`) and domain events                              |
| `RefTestManagement.Infrastructure` | EF Core, job handlers, email (Brevo), PDF/Excel generation, subscriptions, IHF client           |
| `RefTestManagement.Security`       | Permission constants, authorization handlers, dynamic policy provider (no project dependencies) |
| `RefTestManagement.AuditLog`       | Domain-event-driven audit trail — event store, EF Core interceptor, retention                   |
| `RefTestManagement.Auth0`          | Auth0 Management API client — permission sync, approver resolution                              |
| `RefTestManagement.Keycloak`       | Keycloak Admin API client — permission sync as API-client roles (selected via `Identity:Provider`) |
| `RefTestManagement.Ui`             | Angular 22 SPA — Apollo Client, GraphQL Codegen, Tailwind CSS, PWA                              |

The allowed dependency direction is recorded in [ADR 0001](docs/adr/0001-layered-architecture.md) and enforced by `ArchitectureDependencyTests`.

`Hosting:Mode` selects `All` (one API process with background services), `Api` (HTTP only), or
`Worker` (background services only). A deployment can run `All` or split `Api` and `Worker`
processes without changing domain/application settings. `Hosting:Provider` selects host-specific
adapters; `State:Mode` remains provider-neutral. See [ADR 0003](docs/adr/0003-container-hosting.md)
and the [deployment guide](docs/DEPLOYMENT.md).

## Getting Started

### Prerequisites

| Requirement   | Version                                                         |
| ------------- | --------------------------------------------------------------- |
| .NET SDK      | 10.0+                                                           |
| Node.js       | 22.x+                                                           |
| Database      | SQL Server 2019+ / Azure SQL, PostgreSQL, SQLite, or MySQL 8.0+ |
| Identity provider | Auth0 tenant (OIDC application and Management API M2M application), or Keycloak realm (see [docs/KEYCLOAK.md](docs/KEYCLOAK.md)) |
| Brevo account | – (optional, for email)                                         |

### Quick Start

```bash
git clone https://github.com/handballbelgium-referees/ref-test-management.git
cd ref-test-management
```

**1. Database** — set `DatabaseProvider` in your secrets (defaults to `SqlServer`), create a database, and apply migrations:

```bash
cd RefTestManagement.Api
dotnet ef database update --project ../RefTestManagement.Migrations.SqlServer
```

Replace `RefTestManagement.Migrations.SqlServer` with the project matching your chosen `DatabaseProvider` (`RefTestManagement.Migrations.PostgreSQL`, `RefTestManagement.Migrations.SQLite`, `RefTestManagement.Migrations.MySQL`). See [docs/CONFIGURATION.md#databaseprovider](docs/CONFIGURATION.md#databaseprovider) for connection string formats.

**2. Secrets** (development) — configure the minimum required settings via user secrets. The examples use Auth0, the default provider.
For the Local provider in Development, use the same local HTTPS port for both [mail origin settings](docs/CONFIGURATION.md#emailtrust).

```bash
dotnet user-secrets set "DatabaseProvider" "SqlServer"
dotnet user-secrets set "EmailTrust:ApplicationOrigin" "https://localhost:7039"
dotnet user-secrets set "EmailConfiguration:BaseUrl" "https://localhost:7039"
dotnet user-secrets set "ConnectionStrings:RefTestManagement" "Server=localhost;Database=RefTestManagement;Trusted_Connection=True;TrustServerCertificate=True;"
dotnet user-secrets set "Identity:Auth0:Domain" "your-tenant.auth0.com"
dotnet user-secrets set "Identity:Auth0:ClientId" "your-client-id"
dotnet user-secrets set "Identity:Auth0:ClientSecret" "your-client-secret"
dotnet user-secrets set "Identity:Auth0:Audience" "your-api-identifier"
dotnet user-secrets set "Identity:Auth0:ManagementClientId" "your-m2m-client-id"
dotnet user-secrets set "Identity:Auth0:ManagementClientSecret" "your-m2m-client-secret"
```

To use Keycloak instead, set `Identity:Provider` to `Keycloak` and configure `Identity:Keycloak:*` with the same kind of values, for example:

```bash
dotnet user-secrets set "Identity:Provider" "Keycloak"
dotnet user-secrets set "Identity:Keycloak:Authority" "https://your-keycloak-host/realms/your-realm"
dotnet user-secrets set "Identity:Keycloak:ClientId" "your-client-id"
dotnet user-secrets set "Identity:Keycloak:Audience" "your-api-audience"
dotnet user-secrets set "Identity:Keycloak:AdminClientId" "your-admin-client-id"
dotnet user-secrets set "Identity:Keycloak:AdminClientSecret" "your-admin-client-secret"
```

See [docs/KEYCLOAK.md](docs/KEYCLOAK.md) for the full setup.

Use a separate Machine-to-Machine application for the Management API credentials and grant only
the endpoint-specific scopes needed for permission lookups and startup synchronization. See
[Management API access and permission freshness](docs/CONFIGURATION.md#management-api-access-and-permission-freshness)
for the operations and tenant details that must be verified before deployment.

See [docs/CONFIGURATION.md](docs/CONFIGURATION.md) for the full settings reference (email, languages, scoring, retention, and more).

**3. Run the API:**

```bash
dotnet run
```

Available at `https://localhost:7039`, with GraphQL at `/graphql`.

**4. Run the frontend:**

```bash
cd RefTestManagement.Ui
npm install
npm start
```

Available at `http://localhost:4200` (proxies `/graphql`, `/Account`, and `/callback` to the API — see `proxy.conf.json`).

**5. After editing any `.graphql` file**, regenerate TypeScript types:

```bash
npm run codegen
```

**6. Run the tests:**

```bash
dotnet test --solution RefTestManagement.slnx   # backend
cd RefTestManagement.Ui && npm test             # frontend
```

`--solution` is required because `global.json` selects the Microsoft.Testing.Platform runner that xUnit v3 builds on. The frontend uses the `@angular/build:unit-test` builder on Vitest. Both commands run on every pull request, alongside `npm run check:i18n`, which fails the build if the four locale files drift out of sync.

## Background Services

Job processing runs in the API process in `All` mode, or in the separate Worker process in
split mode. The SQL job queue remains durable in either topology; split mode additionally requires
shared Redis for subscriptions, participant session locks, and privacy challenge rate limits.

| Service                    | Runs          | Purpose                                                                  |
| -------------------------- | ------------- | ------------------------------------------------------------------------ |
| `SettingsObservationService` | startup and every 30s | Reports settings coverage from every API, Worker and combined host |
| `BackgroundJobService`     | every 5s by default | Processes queued invitation, result, report and approval mail |
| `RefTestExpirationService` | every 5 min   | Auto-expires pending tests, auto-completes overdue in-progress tests     |
| `SessionPublicationService` | every 15s | Checks due sittings, records closure and publishes eligible results |
| `PrivacyRetentionService`  | daily         | Anonymizes eligible RefTests and deletes expired group memberships |
| `PrivacyWithdrawalCleanupService` | every 15 min by default | Reconciles withdrawals and clears expired verification and roster retry data |
| `AuditLogCleanupService`   | every 24h     | Redacts personal data from audit events past the retention period        |
| `PermissionSyncService`    | after startup | Syncs all permissions to the configured identity provider: Auth0 API resource or Keycloak API-client roles (additive, non-blocking) |

For a detailed diagram of the job-queue flow, see [docs/ARCHITECTURE-DIAGRAM.md](docs/ARCHITECTURE-DIAGRAM.md).

## Development Workflow

- **Branches**: `main` (default, protected, every push triggers an automatic pre-release) → `release` (protected, promoted manually for stable releases with a fast-forward-only sync back to `main`); use `feat/*`, `fix/*`, `chore/*` for work in progress
- **Commits**: [Conventional Commits](https://www.conventionalcommits.org/), enforced by commitlint via a Husky `commit-msg` hook
- **Pre-commit**: Husky re-syncs the README's dependency-version tables, then builds the Angular app
- **AI workflow**: follow [AGENTS.md](AGENTS.md) and the [shared workflow guide](.ai/README.md): investigate → complete plan → explicit approval → bounded implementation → validation → read-only review → handoff. Choose per-provider defaults and implementer/auditor/reviewer overrides in [`.ai/models.json`](.ai/models.json); see [model selection and inheritance](.ai/README.md#agent-model-configuration). Tool permissions remain host/user choices; approval is a human workflow gate, not a repository sandbox.
- **AI skills and templates**: use `deliver` for a feature, issue, saved plan, or audit remediation; use `audit` for fresh evidence and a proposed report. [Provider entry points](.ai/README.md#provider-capability-and-evidence) document CLI/IDE/cloud support and limits. Start with the [resource index](.ai/README.md#resource-index) for intake, plan/WPs, audit, remediation, review, PR, and handoff templates. Report publication, remediation, and Git/PR side effects require separate authorization.
- **AI checks**: `node .ai/scripts/sync.mjs --check` and `node --test tests/ai-workflow.test.mjs` validate generated parity and static contracts locally and in the independent PR job, without package installation or AI credentials. See [verification limits](.ai/README.md#maintenance-and-verification); these checks do not prove live provider behavior or human consent.

## Deployment

| Workflow                           | Trigger                    | Purpose                                                                                                            |
| ---------------------------------- | -------------------------- | ------------------------------------------------------------------------------------------------------------------ |
| `pr.yml`                           | PR → `main`                | Build/test validation, i18n parity, SDK container-archive checks, and AI consistency             |
| `beta-release.yml`                 | push → `main`              | Publishes an alpha pre-release and deploys to Azure App Service testing                           |
| `stable-release.yml`               | manual, from `release`     | Promotes the candidate and deploys to Azure App Service production                               |

Azure App Service infrastructure is managed outside this repository. Local Podman Compose assets
support development and do not provision cloud resources. See
[docs/DEPLOYMENT.md](docs/DEPLOYMENT.md) before configuring a deployment.

## Versioning

[Semantic Versioning](https://semver.org/) via [semantic-release](https://github.com/semantic-release/semantic-release), driven entirely by conventional commit types (`feat` → minor, `fix`/`perf`/`refactor`/etc. → patch, `!` or `BREAKING CHANGE:` → major). Every push to `main` triggers the beta workflow, but semantic-release publishes a pre-release only when commit analysis finds a releasable change. Release badges are regenerated and fast-forwarded to the release branch before semantic-release creates a tag; a failed badge update aborts publication. Stable tags point to the validated candidate, and production deployment waits for the successful fast-forward back to `main`.

## Documentation

| Doc                                                                            | Covers                                                     |
| ------------------------------------------------------------------------------ | ---------------------------------------------------------- |
| [.ai/README.md](.ai/README.md)                                                | AI lifecycle, providers, templates, checks, and limits     |
| [docs/SECURITY.md](docs/SECURITY.md)                                           | Auth0 setup, full permission reference, suggested roles    |
| [docs/KEYCLOAK.md](docs/KEYCLOAK.md)                                           | Keycloak identity provider setup and configuration         |
| [docs/PRIVACY.md](docs/PRIVACY.md)                                             | GDPR data flows, retention, erasure, data-subject requests |
| [docs/CONFIGURATION.md](docs/CONFIGURATION.md)                                 | Full `appsettings.json` reference                          |
| [docs/APPLICATION-SETTINGS.md](docs/APPLICATION-SETTINGS.md)                   | Editable defaults, deployment locks and worker activation |
| [docs/REFTEST-TEMPLATES.md](docs/REFTEST-TEMPLATES.md)                         | Save, apply, update and retire shared exam setups          |
| [docs/PARTICIPANT-GROUPS.md](docs/PARTICIPANT-GROUPS.md)                       | Maintain contacts, review overlaps and recover a draft    |
| [docs/FEATURE-TOGGLES.md](docs/FEATURE-TOGGLES.md)                             | Controls, protected workflows and mail recovery           |
| [docs/DEPLOYMENT.md](docs/DEPLOYMENT.md)                                       | App Service and local deployment procedures               |
| [docs/PROJECT-STRUCTURE.md](docs/PROJECT-STRUCTURE.md)                         | Annotated directory tree                                   |
| [docs/ARCHITECTURE-DIAGRAM.md](docs/ARCHITECTURE-DIAGRAM.md)                   | Background job-queue flow in detail                        |
| [docs/adr/0001-layered-architecture.md](docs/adr/0001-layered-architecture.md) | Backend dependency rule, known violations                  |
| [docs/adr/0002-multi-replica-state.md](docs/adr/0002-multi-replica-state.md)   | Redis-backed shared state, event delivery, email retries   |
| [docs/adr/0003-container-hosting.md](docs/adr/0003-container-hosting.md)       | Provider-neutral combined/split container hosting          |
| [docs/adr/0004-permission-revocation.md](docs/adr/0004-permission-revocation.md) | Permission revocation latency and cache invalidation       |

## License

Copyright (c) 2026 Kristof Gilis. All rights reserved.

This repository is publicly accessible for **educational and reference purposes only**. It is **not open-source** and is governed by a custom [Source Available – Educational Viewing Only License](LICENSE).

**You may:**

- Read and study the source code for personal learning

**You may NOT:**

- Use, copy, or incorporate any part of this code into your own projects
- Deploy or run this software in any production environment
- Distribute, sublicense, or sell this software
- Modify or create derivative works

For any use beyond personal study, contact [kristof.gilis@outlook.be](mailto:kristof.gilis@outlook.be).

## Authors

- **Kristof Gilis** – _Initial work and maintenance_

## Acknowledgments

- Handball Belgium for the requirements and domain expertise
- IHF (International Handball Federation) for the rules content
- The open-source community for the tools and libraries this project builds on

## Support

- **Issues**: [GitHub Issues](https://github.com/handballbelgium-referees/ref-test-management/issues)
- **Discussions**: [GitHub Discussions](https://github.com/handballbelgium-referees/ref-test-management/discussions)

**Made with ❤️ for Handball Belgium**
