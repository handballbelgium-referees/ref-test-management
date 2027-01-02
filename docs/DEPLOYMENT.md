# Deployment guide

Azure App Service is the supported hosted release target. `Hosting:Mode`, `Hosting:Provider`,
`State:Mode`, and `DatabaseProvider` are independent choices; see the
[configuration reference](CONFIGURATION.md). Azure infrastructure is managed outside this
repository.

| Target            | Release path                         | Infrastructure/code ownership                                                                             |
| ----------------- | ------------------------------------ | --------------------------------------------------------------------------------------------------------- |
| Local             | Podman Compose for development       | Local-only services and data; no cloud resources                                                          |
| Azure App Service | Beta/stable GitHub Actions workflows | GitHub Actions deploys to the configured Web App; Azure infrastructure is managed outside this repository |

Configure the App Service names through the existing `AZURE_WEBAPP_TESTING_NAME` and
`AZURE_WEBAPP_PRODUCTION_NAME` secrets. No Azure infrastructure or deployment resources are
provisioned by this repository.

For releases that include #938, follow the [diagnostic cutover](#diagnostic-cutover)
before starting hosts. Its recovery checks apply to every feature rollback below.

## Trusted mail destinations

**Before merging a change that triggers Azure testing**, check every testing slot and role.
Repeat separately before stable rollout. Follow the [origin rules](CONFIGURATION.md#emailtrust).
Keep the role, revision, review and outcome in private operating records. Keep addresses,
screenshots of settings and secret values out of tickets and PRs.

1. Confirm DNS ownership, root routing, trusted proxies, certificate chains and outbound rules
   for the application and any separate logo host. Verify direct HTTPS access without redirects,
   subpaths or a custom mail gateway. Coordinate any origin change with unexpired links.
2. Save the previous binary and protected configuration. Provision `EmailTrust__ApplicationOrigin`
   before upgrading. Compare it with `EmailConfiguration__BaseUrl` on each API and Worker.
   Check `EmailTrust__LogoOrigin` and `EmailConfiguration__LogoBaseUrl` together if used.
   Compare the approved destinations across roles privately. The editable settings fingerprint
   and one healthy role cannot verify this agreement.
3. Isolate dispatch and drain in-flight sends. Preserve queued items, reservations and receipts.
   Avoid running old and new senders together. Start the combined host or each split role under
   controlled admission. Confirm readiness and absence of [mail configuration errors](OPERATIONAL-DIAGNOSTICS.md#mail-startup-failures).
   Check the local bundle or direct HTTPS logo fetch as appropriate.
4. Verify the four [landing routes](SECURITY.md#mail-destinations) and confirm proxies and provider
   tracking preserve the fragment without disclosing it. Use synthetic checks. Obtain separate
   authorization for any real verification message. Reopen dispatch after all roles pass.

**Recovery.** Stop affected dispatch, restore the last approved matching configuration on every
role, restart and repeat verification. Prefer correcting configuration or rolling forward. If an
older binary is needed, isolate outbound delivery until equivalent protections are established.
No database downgrade or queue rewrite is needed. A restart changes future messages only.
Where safe, retain the previous approved route for outstanding links. Never forward a bearer
link to a new host or assume an accepted email can be recalled. For possible misdelivery,
contain the incident, preserve evidence and notify the [privacy owner](GDPR/GDPR-DSAR-PROCEDURE.md)
privately. Follow approved credential and access recovery procedures.

## Local containers

### Isolated Podman Compose stack

Run the isolated local project from Git Bash with `uv`, Podman, .NET,
Node/npm, and OpenSSL available on `PATH`:

```bash
uv run --script infra/local/start.py
```

Before preparing the stack, the launcher asks for a hosting mode and database provider. Choose
**Combined** to run the API and background processing in one API container, or **Split** to run
separate API and Worker containers. These set `Hosting:Mode=All` or `Hosting:Mode=Api` on the API;
the Worker runs with `Hosting:Mode=Worker` in Split mode. The database choices are SQL Server,
PostgreSQL, SQLite, and MySQL.

The uv script metadata supplies the pinned InquirerPy terminal prompts.
The launcher creates a separate rootless Podman WSL machine named `rtm-local` (4 CPUs,
6 GiB memory, user-mode networking) if it does not exist, builds the Angular assets, publishes the
API and Worker OCI images with the .NET SDK, and starts `compose.local.yaml` as project `rtm-local`.
It uses a dedicated DNS-disabled bridge with static SQL/Redis addresses and
explicit host mappings, avoiding the user-systemd-bus requirement of rootless bridge DNS on this WSL
machine. It does not change the default Podman connection or touch containers, networks, or volumes
in other machines. The separate machine avoids changing/restarting an existing 2-GiB Podman machine.
If you have a previous local stack, run `podman machine stop rtm-azure-local` before starting this
renamed stack so the published ports are released. That old machine, its database volumes, and its
ignored settings are left untouched and are not migrated.

Use Up/Down and Enter to select the hosting mode and database provider; Ctrl+C cancels either prompt.
The launcher does not save selections between runs. The selected server-backed provider starts only
its matching database service. SQL Server remains bound to
`127.0.0.1:11433`, PostgreSQL to `127.0.0.1:15432`, and MySQL to `127.0.0.1:13306`. SQLite starts
no database server and stores its
database file in a persistent named volume shared by the migration and selected application
containers.
Each provider uses a separate persistent data volume; switching providers does not migrate or share
database contents. The PostgreSQL service stores data in the `postgresql-data-18` volume mounted at
`/var/lib/postgresql`, as required by PostgreSQL 18+ images.

The compose stack also runs authenticated TLS Redis, a one-shot Worker migration, the selected
application topology, and a Caddy TLS edge. Application processes use `Hosting:Provider=Local` and
`State:Mode=Shared`; local configuration comes from the image settings, API User Secrets, and Compose
environment overrides. The Worker sets `DOTNET_ENVIRONMENT=Development` because it uses the Generic
Host. The API is at `https://localhost:7039`; Caddy terminates TLS with the trusted .NET localhost
development certificate and proxies to the API over the isolated Compose network. No HTTP API port
is published to the host; split API/Worker internal traffic remains HTTP. The selected provider's
named data volume persists after `down`.

After startup, the launcher watches application and UI source files and automatically rebuilds the
container images when they change. Changes are debounced briefly; UI changes also rebuild and copy
the Angular assets. The launcher reruns database migrations and recreates only the selected API
and/or Worker containers; the database, Redis, and HTTPS proxy remain running. Build errors are
reported in the launcher. Generated outputs, dependency folders, and build directories are excluded
from watching. This is rebuild-and-restart, not .NET Hot Reload; the browser may need a manual
refresh after a UI update. Press Ctrl+C to stop watching and remove the project's containers.
Persistent database volumes, the isolated Podman machine, and its external network remain.

If the launcher reports that the HTTPS development certificate is missing or untrusted, run
`dotnet dev-certs https --trust` once and rerun the launcher. The launcher checks certificate trust
and exports the certificate/key to ignored local files; it does not change the host certificate
trust store.

Configuration follows the .NET provider order: `appsettings.json`,
`appsettings.Development.json` when present, the API project's User Secrets, then environment
variables. The launcher does not generate or mount a local `appsettings.Development.json`; values
not overridden by User Secrets or Compose therefore come from the image's appsettings files. In
particular, base `PrivacyConfiguration` values remain in effect unless you provide local overrides.
The launcher copies the full API User Secrets file to an ignored path mounted read-only at the
standard .NET User Secrets location in both containers. The Worker image is published with the API
project's `UserSecretsId`, without changing the Worker project's host-development settings.
Optional `Identity__Auth0__<Key>` environment variables are passed through by Compose and override User
Secrets. Both Compose hosts set `EmailConfiguration__BaseUrl` and `EmailTrust__ApplicationOrigin`
to `https://localhost:7039`. They clear the logo URL and logo approval so local Development
uses the bundled `RefTest-logo.png` offline. Rebuild both hosts after changing that asset.
The local database provider, connection string and these mail settings override matching
User Secrets values. The launcher generates a provider-neutral local
database password; existing ignored `.env` files with `MSSQL_SA_PASSWORD` remain supported. Generated
local credentials, the copied User Secrets file, and TLS certificates are ignored.

The active provider is selected by `Identity:Provider` (`Auth0` or `Keycloak`). With `Auth0`, the
Management M2M credentials allow permission refresh and approver lookup. The Worker also runs
additive permission sync at startup: it may add missing application permissions to the resource
server selected by `Identity:Auth0:Domain` and `Identity:Auth0:Audience`. Keep those settings
pointed at the intended Auth0 tenant/API; the required Management API scopes are listed in
[CONFIGURATION.md](CONFIGURATION.md#management-api-access-and-permission-freshness). With `Keycloak`,
the API and Worker use the `Identity:Keycloak:*` service account to read user roles and add missing
permission roles to the `reftest-api` client (see [KEYCLOAK.md](KEYCLOAK.md)). The sync does
not assign user roles or modify user metadata. If the M2M client lacks the required read scopes,
login permission refresh fails closed. If resource-server read or update scopes are missing,
startup sync logs a sanitized failure and the app continues without syncing. Before building the
stack, the launcher requires non-empty values for the keys of the selected provider, from the API
project's User Secrets or environment overrides. With `Auth0` (the default when `Identity:Provider` is unset)
these are `Identity:Auth0:Domain`, `ClientId`, `ClientSecret`, `Audience`, `ManagementClientId`, and
`ManagementClientSecret`. With `Keycloak` these are `Identity:Keycloak:Authority`, `ClientId`,
`ClientSecret`, `Audience`, `AdminClientId`, and `AdminClientSecret`. Its error names missing keys without
showing values.

Because the full API User Secrets store is loaded, the Worker may send pending email jobs through
the configured Brevo account to the configured recipients, and the application may call the
configured IHF endpoint. These local external calls are enabled intentionally; keep the User
Secrets store pointed at the intended services and test recipients.

This reproduces the selected local application topology and shared TLS state, not a cloud provider's
managed identity, Key Vault, database authentication, ingress, scaling, or rollout. The server-backed
providers use local-only database credentials, and SQLite uses a local file; never reuse this
configuration or its generated secrets outside local development.

To inspect or stop only this project:

```bash
podman --connection rtm-local compose --project-name rtm-local \
  --file compose.local.yaml --env-file infra/local/.env \
  --profile SqlServer --profile PostgreSQL --profile SQLite --profile MySQL ps
podman --connection rtm-local compose --project-name rtm-local \
  --file compose.local.yaml --env-file infra/local/.env \
  --profile SqlServer --profile PostgreSQL --profile SQLite --profile MySQL down
```

Do not add `--volumes`/`-v` when stopping; that deletes this project's provider data volumes. The
named Podman machine, its images, the external project network, and database volumes remain available
for the next run. Rerunning the launcher rebuilds/recreates this project's containers while
preserving provider data.

For a single SQL-only container without the API/Worker compose, the SQL Server Linux image is also
available. Use a strong local-only password and `TrustServerCertificate=True` only for development.
See Microsoft's [SQL Server Linux container quickstart](https://learn.microsoft.com/sql/linux/quickstart-install-connect-docker).

Never put credentials, plans, state, database passwords, or certificate bytes in the repository.

## Exam scheduling rollout

Release the migration, API, worker and UI as one compatible version. An older worker can
misinterpret the new invitation payload. An older API can ignore the start deadline.

### Rehearse on isolated data

1. Use a fresh, disposable database per provider and synthetic participants. Disable
   external delivery and identity synchronization. Check the effective provider and
   destination before any write. Follow [migration setup](CONFIGURATION.md#exam-scheduling-migration)
   and the [disposable server settings](CONFIGURATION.md#exam-sessions-migration).
2. Check for pending model changes and list migrations for the matching provider project.
   Expect `AddExamSessions` followed by `AddExamScheduling`. For releases including
   `AddRefTestScoring` and `AddResultPublication`, complete the [scoring](#scoring-cutover)
   and [publication](#result-publication-cutover) steps before starting any host.
   Test an empty upgrade, then
   upgrade a populated copy and repeat. Compare counts, settings, links, results and the
   index on `Status`, `IsAnonymized` and `StartBeforeUtc`. Rehearse downgrade to
   `AddExamSessions` and reapply only on a throwaway copy.
3. Run `ExamSchedulePersistenceTests` and `ExamSessionPersistenceTests` on each provider.
   Run both full suites as well. The backend `ExamScheduleWorkflowTests` uses the GraphQL
   schema, SQLite and queued jobs with a controlled clock, test identities and intercepted
   mail requests. The Angular `exam-schedule-workflow.spec.ts` uses application routes
   and generated operations with simulated GraphQL responses. Neither verifies a live
   identity provider or inbox.
4. With an organizer, a restricted staff identity and two separate participant profiles,
   verify [the example window](../README.md#scheduling-an-exam). Check early access, a
   single first start, approval at cutoff, rescheduling a waiting sibling and a running
   timer with extra time. Compare totals across roster pages. Review the four languages
   in the staff screens, participant screens and captured invitations.

### Deploy and verify

1. Where data exists, take a backup and verify a restore on an isolated copy. Record
   aggregate counts of pending, running and completed attempts and outstanding mail.
   Pause writes and outgoing jobs. Drain in-flight deliveries and stop all old writers,
   including combined API and worker hosts. Reconcile uncertain provider outcomes.
2. Check UTC clock synchronization and IANA time-zone data on every host. Confirm that
   the API and worker share the [Data Protection key ring](SECURITY.md#data-protection-key-ring)
   used by existing links and retries. Keep keys available through the upgrade.
3. Keep all combined hosts and workers stopped. Install the compatible API and worker
   together. Run the [one-shot migration](CONFIGURATION.md#applying-migrations) for the
   configured provider, even for a normally combined deployment. Verify migration history,
   the index and counts. Blocking network delivery alone still lets a worker claim jobs
   and spend retries.
4. Start an isolated instance in `Hosting:Mode=Api` with public traffic still paused.
   Verify [staff grants](SECURITY.md#suggested-roles) and sample effective deadlines on
   legacy scheduled and unscheduled attempts. Use synthetic cases on the rehearsal copy
   to check old links and refused starts without changing participant records.
5. Before enabling dispatch, use a read-only aggregate over the queue at a single UTC
   instant. Count pending and reclaimable processing jobs separately by job type. Include
   only due, unlocked rows below `BackgroundJobConfiguration:MaxAttempts`, allowing for
   one more attempt on a reclaimed lease. Compare invitation counts with approved, unsent,
   non-anonymized pending attempts whose dispatch is due and start deadline is still ahead.
   Investigate differences, stale revisions, old jobs without send intent and uncertain
   deliveries. Keep [payloads and credentials](PRIVACY.md#exam-schedules-and-invitations)
   out of logs. Queue counts alone cannot establish deliverability.
6. Only when the checks agree and dispatch is authorized, start the split worker or
   replace the isolated API with the combined `Hosting:Mode=All` instance. Resume writes.
   Check the first batches for unexpected deferrals, failures and duplicate deliveries.
   Enable the UI after the API and worker are ready.

### Stop and recover

Hold the release if any provider or acceptance check remains unverified, eligibility differs
between components, mail goes to a stale target, access controls regress or data is exposed.
Pause writes and dispatch first. Before any new windows or payloads are persisted, reverting
the binaries while retaining the additive schema is an option only after verifying old
readers and writers against a restored copy. Once new data exists, reconcile accepted mail,
preserve the queue and fix forward. A down migration discards timing data and cannot undo
an accepted email. Never run that rehearsal against a shared or production database.

## Scoring cutover

Deploy matching UI, API, worker and migration binaries. Rehearse on isolated copies
first. Verify the provider, database, migration history and a tested recovery copy.
Check that the chosen provider's migrations include `AddRefTestScoring` immediately
after `AddExamScheduling` in both the API and worker outputs.

### Prepare and drain

1. Inventory attempts by status, session links, missing policies where available and
   pending result and report jobs. Compare the six effective [scoring settings](CONFIGURATION.md#scoreconfiguration)
   on every old API and worker with the operator's record. Resolve any differences.
   Keep the verified values available for the one-shot job, including zeros and false.
2. Pause creation, new starts, staff changes and unrelated queue producers. Allow
   participants to resume and submit. Keep expiration processing running until all
   active timers, including extensions, finish on the old version. Resolve failed
   completions there. Keep withdrawn records excluded.
3. When upgrading to publication, pause delivery and retain pending mail and reports
   for the compatible worker. Reconcile in-flight requests. Stop old workers and writers,
   verify zero runnable exams in progress and take a consistent recovery copy.
   Preserve the queue. Do not complete or delete exams to get past the check.

### Apply and verify

For a verified empty store, the ordinary [migration](CONFIGURATION.md#applying-migrations)
is sufficient. For a populated store, set the verified provider, connection and
all six scoring settings explicitly on the migration worker. Run the following from
the new worker's published directory while the application is offline.

```text
dotnet RefTestManagement.Worker.dll --migrate --initialize-scoring
```

This applies the schema and then [adopts the verified rules](CONFIGURATION.md#scoring-policy-migration)
in a separate serializable transaction. Check the aggregate `ScoringPolicyUpgrade`
audit counts against the inventory and confirm all historical grades and queue
counts are unchanged. Repeating the command with the same settings should produce
no new adoption event. A running exam or conflicting session rules block adoption.
Keep traffic closed and investigate any failure. A successful schema migration by
itself does not prove readiness. For a release including `AddResultPublication`,
continue with [publication adoption](#result-publication-cutover) before starting hosts.

Start the new API and worker with traffic still paused. A combined host applies
schema migrations automatically. Both hosting modes check for missing policies
before serving work. Keep old writers stopped. Test a cached client and a tab left
open across the upgrade. Retire stale assets and require a reload because old
screens can calculate a verdict using today's defaults. On the rehearsal copy,
verify a fresh draft, a roster addition, a completed exam, a worker delivery to a
test sink and regeneration of a historical report. Verify the
[scoring grant](SECURITY.md#assigning-scoring-permissions) separately. Before
release, validate the deployed IHF scoring contract and mail handoff in an
authorized controlled environment.

### Delayed jobs and recovery

New result jobs identify the completion and look up the current recipient at
delivery. The worker rechecks the claim and result before provider handoff.
Review rejected legacy jobs individually. A legacy report needs identifiable
historical completions matching the stored rows. Its old pass flags are ignored.
A quarantined report must be regenerated from current authorized data. Reconcile
any uncertain mail acceptance with the provider before authorizing a fresh send.
A reset, withdrawal or deletion cannot recall mail already accepted by a provider.

If cutover fails before any new writes, restore the verified copy in isolation
and repeat the [diagnostic checks](#diagnostic-cutover) on a compatible build.
After new writes, pause and reconcile them, protect recorded grades and prefer
a forward fix. Never drop live policy columns,
overwrite new results with an older backup or replay delivered mail.

## Result publication cutover

Deploy matching migration, API, UI and worker builds together. An old API or sender
can bypass a hold. Keep incompatible instances and automatic restarts disabled.

1. **Rehearse offline.** Use synthetic data, captured mail and disposable stores
   for SQL Server, PostgreSQL, SQLite and MySQL. Check each provider's own migration
   history and pending model changes. Exercise empty and populated upgrades from
   `AddRefTestScoring` to `AddResultPublication`. Only on an isolated copy before
   any release, rehearse a downgrade to `AddRefTestScoring` and reapply. Verify
   recovery from backup separately.
2. **Prepare the maintenance window.** Check UTC clock agreement, protection keys,
   [defaults](CONFIGURATION.md#result-publication) and [staff grants](SECURITY.md#assigning-publication-permissions).
   Inventory active attempts, historical completions missing IDs, mixed sittings,
   prior deliveries and outstanding result, report and export jobs. Pause creation,
   new starts and staff changes. Allow running exams, extensions and grading to finish.
   Postpone if timers remain. Quiesce workers, resolve in-flight provider acceptance,
   stop old APIs and take a verified recovery copy with the queue intact.
3. **Adopt offline.** Set the verified provider and connection on the migration
   worker. Complete [scoring initialization](#scoring-cutover) first if needed.
   An empty store needs only the [schema migration](CONFIGURATION.md#applying-migrations).
   For an existing store run this one-shot command from the new worker's published
   directory, including for a normally combined host.

   ```text
   dotnet RefTestManagement.Worker.dll --migrate --initialize-publication
   ```

4. **Reconcile.** Compare `PublicationUpgrade` audit counts (`sessionCount`,
   `attemptCount`, `reviewCount`, `ambiguousCount`) with the inventory and
   [adoption rules](CONFIGURATION.md#result-publication-migration). Verify that
   timers, grades and pending jobs survived. Repeat the command with unchanged
   settings. Expect no new disclosures, adoption event or notification. Investigate
   ambiguous history and missing bindings before allowing sends.
5. **Verify before resuming.** Both runtime hosts check readiness. Keep traffic
   paused and start the compatible UI and API in `Api` mode with shared state.
   Check a cached client's raw responses for withheld grades and answers. Retire
   obsolete assets. After delivery is authorized, start the matching `Worker` or
   replace the isolated API with the combined `All` host. Only `Worker` and `All`
   process closes and delivery. On the rehearsal system exercise both topologies
   with one pending score and one delayed review. Revisit through valid invitations,
   verify a later close after an extension and inspect captured mail and exports.
   Resume traffic only after these checks pass.

### Publication monitoring and recovery

During a rolling restart, an existing worker can close a sitting between the
new host's session and attempt readiness reads. If readiness fails during a
release, keep the new instance out of rotation and retry against fresh state.
If the failure persists, investigate the stored bindings before considering
offline adoption. Never run the initializer against an active deployment.

Use restricted, read-only aggregate checks. Retain counts and age bands only. Keep
identifiers, addresses, tokens, grades, answers, payloads and exception text out
of dashboards and incident notes.

| Watch | Investigate and recover |
| --- | --- |
| Open sittings with overdue `NextPublicationCheckUtc` | Check worker health, clocks, running attempts and expiration failures. The 15-second sweep takes up to 32 sittings and can defer a failed check for two minutes. Restart the compatible worker to catch up. Never force a close by editing timestamps. |
| Completed scores and reviews still held, grouped by blocking reason | Separate manual holds and open sittings from repeated processing failures. Check the last start deadline, extension, grace and successful grading. Route manual decisions to authorized staff. |
| Failed jobs, overdue queued deliveries, stranded `InFlight` and `Reconciliation` intents | Check live claims and provider acceptance. A confirmed rejection can retry within queue limits. Uncertain acceptance blocks further dispatch for that completion. Preserve the evidence and escalate unresolved cases. Never replay accepted mail or clear a hold to force a send. |
| `PersonalDataExportFollowUpRequired` events and unresolved privacy cases | Have the designated privacy contact reconcile [follow-up](SECURITY.md#export-follow-up) against the restricted case record. A flag can precede a failed delivery. |

During an incident pause affected writes and delivery, including combined hosts.
Before new writes or disclosure, recover the verified copy in isolation and repeat
the upgrade. Once results have been published, preserve releases, cycles, receipts,
audit and delivery intents. Reconcile outstanding work and roll forward. A stale
restore can re-expose withheld content or resend accepted mail.

## Application settings rollout

Follow the [settings runbook](APPLICATION-SETTINGS.md#rollout-and-verification)
before enabling edits. For a clean installation, run the existing
[migration-only command](CONFIGURATION.md#applying-migrations) once to apply
`AddApplicationSettings`, `AddFeatureDeliveryControls`, `AddRefTestTemplates` and
`AddParticipantGroups`.
Start matching versions with the same inherited
editable defaults, locks and expected role list. The API's checked-in example
does not provision the separate Worker. Verify the Worker environment independently.

Withhold settings edit grants during rollout. Confirm zero overrides on first
installation, correct role counts and two matching host observations. Compare
against the external deployment inventory. Restart Workers or combined hosts
after polling or batch changes and verify that every worker reports both values.
Restarting only the API in a split deployment cannot activate these settings.

If the page is unavailable, see [recovery and binary rollback](APPLICATION-SETTINGS.md#recovery).
An explicit deployment lock can enforce a verified default on every host when
the store is readable. Drain version 3 planning jobs before moving to an older
binary. Keep the additive tables and audit history.

## Feature toggle cutover

1. Rehearse on isolated data with synthetic exams and captured mail. Verify a restore
   of the database and protection key ring. Record the version, settings revision,
   override and lock counts, host roles, due work and outstanding claims. Keep sensitive
   values and individual identifiers out of deployment evidence.
2. Withhold edit access, stop new optional requests and drain old producers and
   senders, including combined hosts. Keep essential exams, privacy and publication
   processing available. If this is infeasible, arrange a quiet cutover window first.
   An older consumer can ignore a pause, reject a new override or mishandle a new job.
3. Run the [provider migration](CONFIGURATION.md#feature-delivery-controls-migration)
   once. Check history for the selected provider and preservation of ordinary overrides,
   existing jobs, attempts and due times. Use matching migration, API, worker and UI
   versions. Initially omit the new keys so existing capabilities stay enabled.
4. Verify identical inherited controls, locks, expected roles and shared protection
   keys. Check [staff report destinations](CONFIGURATION.md#reportconfiguration)
   independently on each process. Confirm fresh, compatible observations and no drift.
   A combined installation normally reports one `All`. With two APIs and two Workers
   in Shared mode expect four matching observations. Wait for
   [stable reports](APPLICATION-SETTINGS.md#worker-activation) before enabling edits
   or optional delivery.
5. Check viewer and editor grants separately. With an authorized operator, save
   a low-impact choice such as hiding column preferences. Verify both fresh staff
   capabilities and the audit event, then restore inheritance. Check every replica.
   In rehearsal also pause and resume each delivery category against a local test
   sink. Exercise a short report pause between polls, a changed format, worker
   restart, an uncertain handoff and erasure. Confirm held work cannot starve expiry
   or privacy jobs.
6. Reopen intake and delivery when all producers and consumers are compatible.
   Monitor aggregate queue age, held and invalidated work, acceptance and
   [unresolved deliveries](FEATURE-TOGGLES.md#resolve-a-partial-or-uncertain-send).
   Verify issued attempts can finish and authorized staff can still release results.

### Feature recovery and rollback

Prefer a reviewed reset or the last approved choices on compatible hosts. If the
editor is unavailable and the store is readable, quiesce optional handoff, apply
verified deployment values and explicit locks on every host and restart together.
Wait for stable observation and compare direct endpoints. Inspect saved values
masked by locks before unlocking. For a corrupt or unavailable store use the
[settings recovery procedure](APPLICATION-SETTINGS.md#recovery).

**Emergency report pause.** Stop report intake and drain in-flight admissions
on all replicas first. Quiesce handoff, enforce the deployment pause consistently,
then allow compatible workers to process invalidation under that pause. Verify all
unsent earlier requests are invalidated and no older producer can commit late.
Keep intake closed until this is proven. A short environment change can escape
observation. Only a committed settings transition records the durable pause revision.

**Before returning to an older binary**, verify that it retains the
[diagnostic safeguards](#diagnostic-cutover). Pause optional intake and handoff.
Keep the [recipient correction safeguards](#recipient-correction-cutover) in place.
Check the [participant group rollback conditions](#participant-group-rollback)
before removing any privacy or retention support.
Reconcile accepted, uncertain and partial sends. Settle incompatible queued work,
including version 2 staff reports and any version 3 planning jobs the target cannot
read. On compatible binaries restore every feature override to inheritance. Check
that the stored format, IDs, payload length and lock list fit the target reader.
Remove unsupported deployment keys and locks from the older deployment. Keep the
additive schema, pause revision, receipts, key ring and audit history. Never run a
live down migration. If any restriction, report invalidation or outstanding
commitment would be lost, keep compatible binaries running and repair forward.

## Shared template rollout

1. Agree on the shared library owner, intended editors and first review date.
   Record the settings revision, overrides, locks, active workloads and host roles.
   Verify a database restore in isolation. Keep participant access available and
   withhold settings edits during the upgrade. Leave `Features__Templates` and
   its deployment lock absent.
2. Verify the selected provider has applied [`AddRefTestTemplates`](CONFIGURATION.md#shared-reftest-templates-migration)
   once after `AddFeatureDeliveryControls`. Apply [`AddParticipantGroups`](CONFIGURATION.md#participant-groups-migration)
   next. Version 4 privacy requests use the group tables even when both group
   switches are off. Deploy compatible API, Worker and UI versions.
   Check matching catalog version 4, expected host counts, fresh
   observations and no drift. A clean install inherits 45 enabled switches and
   three disabled switches covering templates, group management and group selection.
   Verify existing overrides separately.
3. Synchronize [template permissions](SECURITY.md#shared-reftest-templates) with
   the active identity provider. Confirm intended view and edit assignments.
   In rehearsal, use synthetic staff and captured mail. Confirm that a viewer
   can apply a copy, only an editor can change a shared source and participants
   see no library. Run the [staff example](REFTEST-TEMPLATES.md#save-and-apply-a-setup)
   in both creators. Verify the audit trail and restore inheritance.
4. After signoff, an operator opens **Application settings → Feature toggles →
   Creation and participants**, reviews **Shared RefTest templates** and applies
   the change. Verify version 3 and 4 staff capabilities include `Templates`
   for eligible creators only. An unversioned request must retain version 2 and
   ordinary creation. Check existing exams and queued commitments.

## Shared template rollback

Disable `Features:Templates` through a reviewed change. For emergency restriction,
set `Features__Templates=false` and lock `Features:Templates` on all compatible
hosts using the [deployment lock procedure](APPLICATION-SETTINGS.md#deployment-examples).
Verify denial, retained library rows and continuing participant access. Check
permissions, inherited values and any saved choice masked by a lock before recovery.

Before deploying an older reader, first check the [participant group rollback requirements](#participant-group-rollback).
Keep a compatible reader while contacts or related privacy obligations remain.
Remove the lock on compatible hosts while
access is restricted. Restore the switch to inheritance, including any saved
false value, and remove the deployment key. Verify the old reader accepts the
settings payload and use its compatible UI. Follow the [feature rollback checks](#feature-recovery-and-rollback).
Keep the additive table and audit history. A live down migration would delete
all templates. If compatibility is uncertain, repair forward.

## Participant group rollout

1. **Prepare with both controls off.** Inventory active hosts, role owners,
   locks, saved choices, outstanding privacy challenges and verified exports.
   Verify a restore in isolation. Obtain the controller's approval for reusable
   storage, purpose, basis, retention and notice wording, version and effective
   date in all four languages. Confirm how people without exams will be informed
   and how staff will handle [shared mailboxes](PRIVACY.md#staff-assisted-requests-correction-erasure-and-export-support).
   Keep both [group controls](FEATURE-TOGGLES.md#participant-groups) off while
   these decisions are outstanding.
2. **Rehearse the upgrade.** Use disposable stores, synthetic contacts and a
   local mail sink. Check the [migration](CONFIGURATION.md#participant-groups-migration)
   on fresh databases and from `AddRefTestTemplates` for SQL Server, PostgreSQL,
   SQLite and MySQL. Compare aggregate attempt, retry, template, approval, job
   and override counts. Verify a repeat migration leaves them unchanged and
   creates no contacts. Exercise both combined `All` with local state and split
   `Api` and `Worker` hosts with [shared state](CONFIGURATION.md#hosting-mode-and-shared-state)
   and a common protection key ring.
3. **Deploy compatible hosts.** Withhold settings edits and avoid mixed-version
   writes. Run the [one-shot migration](CONFIGURATION.md#applying-migrations) once
   on the selected database. Ship matching API, Worker and UI versions. Compare
   old overrides and pending jobs. Verify catalog version 4 on every reporting
   host and wait for [stable observations](APPLICATION-SETTINGS.md#worker-activation).
   The catalog has 143 settings, 62 editable before locks, including 48 switches.
   Confirm older [capability responses](SECURITY.md#permission-freshness-and-failure-behavior)
   omit both group actions. Keep an incompatible settings page read-only.
4. **Finish the privacy transition.** Before accepting any contacts, let links
   issued under the earlier scope complete or expire. Check the last issuance
   time and [configured lifetime](CONFIGURATION.md#privacychallengeconfiguration)
   rather than assuming a day. Resolve outstanding verified exports and uncertain
   deliveries. Check the published notice, challenge handling, daily expiry and
   staff assistance. Rehearse group-only and mixed requests, an ambiguous address
   and a change before dispatch with optional access off.
5. **Enable in stages.** Have an authorized identity administrator verify the
   [intended grants](SECURITY.md#participant-groups). In **Application settings →
   Feature toggles → Creation and participants**, review and apply **Manage
   participant groups** first. In rehearsal exercise the [staff workflow](PARTICIPANT-GROUPS.md),
   revocation, withdrawal, export and cleanup. Enable **Add participants from
   groups** next for eligible creators. Check both destinations, fresh authorization,
   revision and audit records. Verify that applying a roster alone creates no
   exams or mail. Existing exams require no import or backfill.

Monitor aggregate counts of stale selections, denied operations, pending privacy
work, delivery failures and overdue cleanup. Investigate sustained changes against
worker health, host agreement, clocks and permission verification. Keep contacts,
group names, identifiers, mailbox lookups, challenge values and job payloads out
of release evidence.

## Participant group rollback

Disable `Features:ImportParticipantGroups` first. Leave management on for authorized
corrections where appropriate, or disable `Features:ManageParticipantGroups` too.
If the store is readable, an operator can enforce false with the matching
[deployment values and locks](APPLICATION-SETTINGS.md#deployment-examples) across
all hosts. Check fresh direct requests, including a selection already in a draft.
Verify that issued exams, approvals, retries, deliveries, expiry and privacy
processing continue. Closing access does not erase stored contacts.

Keep compatible APIs and Workers while memberships, pending requests or related
privacy obligations remain. Resolve failures on the compatible version. Before
returning to an older reader, verify the absence of dependent data and requests,
restrict access, remove unsupported overrides (including saved false values),
deployment keys and locks, then [check reader compatibility](#feature-recovery-and-rollback).
Keep the additive schema. A downgrade to `AddRefTestTemplates` drops both group
tables. Rehearse that loss only on a disposable copy. Never restore withdrawn
contacts from a backup, an old exam or a stale draft.

## Recipient correction cutover

This change protects future [mailbox corrections](PRIVACY.md#correcting-a-standalone-exam-address).
It needs no database migration, new permission or feature switch. Confirm the
following conditions for each installation before reopening edits.

1. **Assess earlier edits privately.** Ask the controller and authorized staff to
   check restricted evidence for prior changes where old credentials might still
   work. Arrange targeted renewal or containment and use the
   [privacy request procedure](GDPR/GDPR-DSAR-PROCEDURE.md) for suspected exposure
   or unresolved obligations. Avoid blanket rotation. Keep mailbox inventories
   and case details out of source control and release evidence.
2. **Rehearse on isolated replicas.** Use synthetic attempts and a recording mail
   sink. Confirm a correction invalidates the old invitation and exchanged session
   on every replica. Verify a new session can acquire the lock immediately and a
   late disconnect cannot evict it. Test a held invitation, an outstanding provider
   reservation and a lost save response. Verify privacy intake and unrelated
   active exams continue.
3. **Drain old versions.** Withhold edits and drain old writers, invitation workers
   (including combined hosts), participant lock streams and outstanding reservations.
   [Reconcile uncertain handoffs](FEATURE-TOGGLES.md#resolve-a-partial-or-uncertain-send)
   privately. Pausing mail alone leaves old writers active. Choose a quiet window
   if draining would interrupt a running exam. Keep privacy intake available.
4. **Deploy compatible API, worker and UI versions together.** Check every replica
   and verify no old writer, worker or lock stream remains. Never mix lock formats.
   Check the fresh editor against the deployed schema and verify stale clients
   cannot write without the displayed version and required confirmation. Stop if
   compatibility or safe handoff is unverified. After reopening, monitor sanitized
   aggregate errors, conflicts, holds and unresolved deliveries.

**Recovery.** Stop affected edits and pause optional invitation dispatch through
approved operational controls. Preserve participant access for unaffected exams,
privacy processing, committed revocations and receipt evidence. Reconcile outstanding
mail privately. Repair forward or revert only the editor while keeping the safe
server authoritative. Never restore obsolete credentials from backup, replay
accepted mail or return to a writer that can change the address without revocation.

## Staff session cutover

Release the API, Angular app and service worker together. The
[staff browser contract](SECURITY.md#staff-browser-sessions) has no migration or
[feature switch](FEATURE-TOGGLES.md#staff-session-isolation). Older tabs cannot
conceal a screen they have already rendered. Ask staff to save their work and
close every old tab and installed app window before the change.

### Prepare and rehearse

Inventory other cookie-authenticated clients. Check the public HTTPS origin,
trusted proxy scheme and host, provider return destinations and the
[shared key ring](SECURITY.md#data-protection-key-ring) on every API host.
Preserve origin and browser fetch metadata, cookies, `X-RTM-Staff-Session` and
stream headers through the proxy. Redact sensitive headers and query strings.
Bypass shared caches and the service worker for account calls and GraphQL.
Verify that `/Account/`, `/graphql` and the sign-in callback cannot fall back
to cached HTML and that private responses, including refusals, carry `private, no-store`.

Use an authorized, isolated test installation with synthetic records, captured
mail and two staff accounts A and B with identical grants. Open two tabs in
**one browser profile** so they share cookies. Keep a separate profile as a
control. Run the production browser build and repeat provider-specific checks
with Auth0 and Keycloak. Use controlled delays and failures in the test setup.

| Test | Action and expected result |
|---|---|
| S1 | Edit a roster and filter a list as A. Switch to B in the other tab. Shared tabs lock and clear A's work. The separate profile keeps its own state. |
| S2 | Sign out and sign back in as A. Old drafts disappear. Sliding renewal, token refresh and unchanged grants keep drafts and leave the companion cookie alone. |
| S3 | Interrupt verification with a 503 during a contact edit, settings preview and exam draft. Retry as A, then repeat as B. Only A regains authorized work and focus. Nothing submits on recovery. |
| S4 | Drop tab hints, then disable the channel. Switch after a check. Under a controlled clock, a visible online tab checks again within 60 seconds. Test focus, visibility, online and page restoration. Each return checks before reveal. |
| S5 | Switch before verification, before server admission and after dispatch of a correction, settings change or report. Count server effects. No action runs as B. Reconcile any admitted change as A. B receives no receipt or retry. |
| S6 | Delay profile, permission and capability responses, page reads, timers, dialogs, streams and renewals. Repeat the query as B. Check that old handlers stop, cached results stay cleared and delayed cookies cannot restore A. |
| S7 | Disable and lock `StaffLiveUpdates`, then interrupt settings access. Optional streams stop. Identity checks, authorized recovery and essential roster and privacy operations retain their controls. |
| S8 | Revoke and regrant score, question, group, template and settings access separately. Removed fields and selections stay cleared. Unrelated drafts survive. |
| S9 | Exercise Back, Forward, the browser's page cache and an offline installed app across staff and public routes. Check for stale frames, accessible text, restored inputs, cached responses and navigation loops. Retry online. |
| S10 | In another tab start, resume, extend and submit a participant exam during staff switches and failures. Check progress, session lock and privacy requests. Expect no staff prompt or forced navigation. |
| S11 | Test lock, retry, logout and return in English, Dutch, French and German at desktop width, 360 CSS pixels and 200% zoom. Check keyboard focus, assistive announcements and clipping. |
| S12 | Test both mixed-version directions, two API hosts, delayed cookies, cross-origin refusals, the local proxy and both provider logout paths. Old clients cannot write, new clients stay locked against old APIs, and mismatched cookies require sign-in. Verify renewal across hosts and no false logout confirmation on provider failure. |

Record scenario IDs, fixture labels, status classes, counts, timing, browser and
build versions and outcomes only. Separate simulated checks from browser, provider
and deployment evidence. Stop for exposure, stale writes, participant disruption,
mixed-version bypasses, failed review or missing required evidence.

### Switch hosts and recover

1. Restrict staff traffic at the deployment boundary. Keep participant and public
   operations reachable on the shared GraphQL endpoint. Drain staff streams and
   remove all old API instances from service before admitting staff traffic.
2. Publish the compatible app and worker. Verify the served and installed versions,
   session checks and header enforcement through each host. Reopen staff access
   with one fresh interactive sign-in. Direct stale clients to close and reopen
   the updated app from home.
3. Monitor aggregate unavailable checks, sign-in requirements, binding conflicts,
   reconnects and request volume against the previous permission cycle. Confirm
   local logout separately from provider logout. On suspected exposure, use the
   private incident procedure for #933.
4. On regression, isolate staff traffic again and retire incompatible cached
   shells. Prefer a corrected paired build. During rollback, keep staff routes
   and unbound staff API access closed until a verified pair enforces isolation.
   Use approved targeted session revocation and require fresh sign-in. Preserve
   shared keys, application storage and participant links. Repeat S1, S3, S5,
   S10 and S12 before reopening.

## Shared mailbox verification cutover

1. Keep the assisted privacy channel available. Check the actual deployment and review
   known shared or reassigned addresses with the privacy owner and deputy in the
   [restricted register](GDPR/GDPR-DSAR-PROCEDURE.md). Identify unresolved deliveries
   and withdrawals, especially those already handed to a provider. Historical sharing
   that was never stored cannot be recovered from the current roster.
2. Stop new job pickup, reconcile work already in flight and restrict affected writes
   and self-service traffic. Preserve unaffected participant access. Stop old consumers
   and check that none can restart against the upgraded database. Take an authorized
   recovery copy. Do not mix versions during this cutover.
3. Apply the [mailbox migration](CONFIGURATION.md#shared-mailbox-verification-migration)
   with the new Worker executable and `--migrate`. This exits without starting pollers.
   Use one restricted staff-only `Hosting:Mode=Api` instance to reconcile pending work
   and record known concerns against retained records. Keep Worker and combined
   `All` hosts stopped throughout private reconciliation. Blocking outbound mail
   leaves erasure and retention consumers active. Feature switches cannot stop them.
   Combined deployments may start directly in `All` only after verifying that no
   outstanding concerns require this private step, for example on an empty install.
4. An interrupted scan, missing schema or missing completion receipt requires a
   migration rerun. Resolve missing retry keys privately. Confirm the exact
   `privacy:review-mailbox` grant for the designated operators and denial for ordinary
   staff and broad grants. After private reconciliation, verify startup succeeds on
   each intended host. Check that old verification links cannot restart held work,
   a direct withdrawal affects only its exam, and unambiguous requests still require
   a fresh verification. Then reopen with the matching client.
5. Have an authorized operator check restricted aggregate counts of held exports,
   held withdrawal targets and verified withdrawals interrupted before batch creation.
   Reconcile them promptly with the [private procedure](GDPR/GDPR-DSAR-PROCEDURE.md#review-a-shared-or-disputed-mailbox)
   and investigate uncertain provider outcomes. A new interruption can need
   immediate attention months before its mailbox is due for review.
6. Monitor the separate daily counts of due, overdue, purged and failed checks.
   Investigate failures even when later pages passed. Keep the private calendar
   and original response dates. Do not put addresses, confirmations, lookup values
   or case evidence in operational logs or tickets.

If protection is uncertain, isolate the affected automation, workers and writes again.
Prefer a compatible corrected build. Do not downgrade a live database, discard a hold
or restart an older consumer. After a restore, reconcile the recovery point with the
restricted register before reconnecting services. A restored completion event cannot
establish which decisions occurred after the backup. An older schema that still has
a completion receipt is rejected before migration. Keep it isolated and recover a
consistent schema and data together. Repeat the access, stale-link,
interrupted delivery, direct withdrawal and worker restart checks before reopening.

## Privacy notice cutover

Deploy the API, worker, database and UI for #937 together. A newly migrated
database has **no active notice** until an operator publishes a reviewed edition.
A valid invitation and a legacy version string alone cannot start an exam.

1. **Prepare the release.** Back up the primary, published bundle and shared
   protection keys. Record the expected active and scheduled notice IDs and
   approved candidate digest outside the database. Verify the four published
   locale files, UTC clock on the primary, Brussels time-zone data and the runtime
   retention, controller and contact settings. Compare the public GraphQL
   `identityProvider` result on each serving host with the active edition when
   one exists. Compare the target deployment and the publication command's
   effective `Identity:Provider` with all four candidate recipient paragraphs.
   For a provider change, coordinate the switch with a newly reviewed edition
   at the Brussels boundary. Recheck every serving host against the new edition
   at cutover. Keep hosts with mismatched disclosures out of first-start traffic
   until verified. Earlier editions retain their original wording.
   Confirm each API host uses the intended writable primary. A different or
   restored database can look internally consistent while missing the approved
   revision.
2. **Control traffic.** Drain old writers, delayed deployments and old worker
   versions. Prevent pending starts on older API instances, including direct
   GraphQL calls. Keep a compatible service and shared keys available for running
   exams. If traffic cannot be separated, schedule the change outside active
   exams. Ask participants with old pending tabs to reload the latest application
   and review the new notice. A cached client missing the new fields will fail
   validation. Do not ask participants to restart running attempts.
3. **Migrate once.** Use the established worker migration path against the intended
   provider. Confirm `AddPrivacyNoticeEditions` is applied, creating
   `PrivacyNoticeEditions` and `RefTestNoticeEvidence`. Preserve existing version
   and acceptance times. Never populate missing historical languages or documents
   from current translations.

   ```powershell
   dotnet RefTestManagement.Worker.dll --migrate
   ```

4. **Publish and verify.** Follow [Publishing a privacy notice](CONFIGURATION.md#publishing-a-privacy-notice)
   from the reviewed API package. Check both active and scheduled identifiers on
   each host before and after the Brussels boundary. Query `privacyNotice` in all
   four languages against each host, with and without the earlier published
   revision. Verify the returned language, revision, effective date and
   superseded status. A future link must not expose the new text early. Keep
   instances with unexpected IDs, clock skew, missing content or unsupported
   formats out of first-start traffic. Repeat on each new deployment or restore.
5. **Reopen after verification.** In an isolated rehearsal, confirm on one host
   and exchange and start on another. Verify that changing the active edition
   before first start requires a fresh confirmation without starting the timer.
   Verify a running exam resumes at its original time, a held result stays held
   and an old notice opens in its original language. Check normal and disabled
   optional features. Keep diagnostic records free of participant details,
   invitations, credentials and receipts.

**Recovery.** If the result of a command is uncertain, check the candidate
and current IDs before retrying it. If only a previous edition is present after a
restore, keep new starts closed and recover a consistent archive, evidence, audit
history and keys from the approved recovery point. Reconcile changes after that
point with the controller in the restricted register. Never silently republish
an old backup as current. Use a corrected, archive-aware build. Avoid downgrading
the schema, rolling back to code that accepts only a version string, deleting
evidence or replacing published text. A correction requires a new reviewed
edition. Recheck all serving hosts and refresh cached pending clients before
reopening. Running and completed access must not depend on a new confirmation.

## Diagnostic cutover

[`NormalizeJobDiagnostics`](CONFIGURATION.md#job-diagnostic-migration) permanently
replaces legacy job error text. Use the
[operator guide](OPERATIONAL-DIAGNOSTICS.md) for provider checks, triage and recovery.

1. **Prepare.** Confirm a protected backup, a tested compatible fallback and a
   rollback owner. Review access, retention and holds for logs, monitoring agents,
   alerts, exports and backups. Verify synthetic failures through each destination.
   Block release if any destination is unverified or exposes the test data.
2. **Stop writers.** Schedule around active exams. Drain requests and in-flight
   deliveries, reconcile reservations and stop old producers, workers and combined
   hosts. Prevent automatic restarts. A feature pause still allows maintenance
   writes. Record aggregate counts by job status and disposition.
3. **Migrate offline.** Run the [one-shot Worker command](CONFIGURATION.md#applying-migrations)
   once against the intended database, including for combined deployments.
   Verify the provider's migration ID, zero invalid codes, unchanged queue counts,
   retries and receipts, and safe process output. Keep old writers offline.
4. **Resume in stages.** Admit only matching builds. Start one combined instance
   or the API and separate Worker under controlled traffic. Verify the first polls,
   dispatch pause and resume, privacy cleanup and authorization before reopening.

If data leaks, delivery repeats, receipts disagree or access changes unexpectedly,
stop affected writers and collectors. Repair forward or use the verified fallback.
Never restart a free-text writer. After interruption or restore, isolate the database,
block delivery and follow the [recovery procedure](OPERATIONAL-DIAGNOSTICS.md)
even if migration history is current. Reconcile privacy actions, notice editions,
publication and pending deliveries before reconnecting.

## Deployment gates

- Azure App Service: configured Web App names, runtime settings, database connectivity, and
  managed-identity access to required Azure services.
