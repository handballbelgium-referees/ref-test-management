# Application settings

Use **Application settings** on the home page (`/settings`) to review installation-wide
defaults. The page lists 143 keys. Editors can change 12 live defaults, two worker
controls and 48 [feature toggles](FEATURE-TOGGLES.md) before deployment locks.
Participants use their invitation links as usual. Operators still manage
credentials, infrastructure, privacy and other protected configuration.

- [Review a change](#review-a-change)
- [Which value wins](#which-value-wins)
- [Deployment examples](#deployment-examples)
- [When changes take effect](#when-changes-take-effect)
- [Configuration matrix](#configuration-matrix)
- [Rollout and verification](#rollout-and-verification)
- [Recovery](#recovery)
- [Extending the workflow](#extending-the-workflow)

## Reviewing mail destinations

Search for `EmailTrust` or a translated setting label to find both approvals. The application,
logo and Brevo URLs and both trusted origins are status-only on API and Worker. Their values
stay hidden. The editor cannot preview, apply or reset them. The Brevo key remains a secret.
Follow the [deployment checklist](DEPLOYMENT.md#trusted-mail-destinations) for changes, including
a private comparison across roles and a restart. A future URL editor must use the same policy
for preview and apply, with trust managed independently by deployment operators.

## Review a change

1. Ask the identity administrator for [settings access](SECURITY.md#assigning-settings-permissions).
   A viewer needs `settings:view`. An editor needs both `settings:view` and `settings:edit`.
   Confirm that host reporting is complete before editing.
2. Search or choose a category. Expand a setting for help. Check its current source,
   deployment default, impact and any active lock. Use **Restore inherited value** to
   remove a saved choice. Changing the search leaves the draft intact.
3. Choose **Review changes**. Compare the current and proposed values, including resets
   and any overrides that pin the current default. Check the activation time for each
   item. For feature changes review the affected actions, prerequisites, impact on
   existing exams and queue estimates. Check both direct changes and saved choices
   that would become available again. **Cancel** returns to the draft. Editing it
   requires another review.
4. Choose **Apply changes** within five minutes. The server verifies the editor again
   and checks the revision, inherited inputs, locks and full set of changes. Each of the
   62 editable keys can appear once per request. A set needs one matching typed value.
   A reset takes none. An invalid change rejects the whole batch.
5. Check the refreshed values. For worker changes, follow [activation](#worker-activation).
   For menu changes, reload the app when convenient. An auditor with `audit-logs:view`
   and access to the audit browser
   can verify the `ApplicationSettingsChanged` event, staff actor, UTC time, revision,
   actions and safe differences. A commit writes one event in the same transaction.
   Preview, rejection and unchanged state produce none.

If the review expires, repeat it. If someone else saved first or the connection broke,
check the fresh read before retrying. Use **Resume draft** for remaining eligible changes
and review again. If access was revoked, sign in with appropriate access before checking
the result. Never copy confirmation material into logs or incident notes.

## Which value wins

Each process validates its own inherited values at startup. The usual .NET provider
order still applies within that layer. Built-in defaults and configuration files can
be overridden by development User Secrets where enabled, environment variables
(including Azure App Service settings) and command-line values. A source label can
also indicate a deployment provider or a list assembled from mixed sources.

The first run uses inherited values at revision zero. Startup does **not** copy Azure
settings or files into the database. The shared store holds only explicit typed
overrides and revision metadata. A reset of the last override still advances the
revision. For each editable key the server takes the first applicable value below.

| Order | Condition | Effective value |
| --- | --- | --- |
| 1 | Deployment lock | Current inherited value. The saved override, if any, stays hidden behind the lock. Editing and reset are blocked. |
| 2 | Saved override | Saved value, even if it is zero, false or equal to today's inherited value. |
| 3 | Otherwise | Current inherited value, including any environment override. |

For example, set the pass mark in Azure to 80. A fresh exam draft uses 80 until an
editor saves 75. Changing Azure to 85 and restarting all processes leaves 75 in use.
Lock the key and restart to enforce 85. Unlock and restart to bring back 75. Restore
inheritance through the page to follow 85 and later deployment changes. Changing
Azure settings alone never creates a lock. A UI save never writes to Azure.

## Deployment examples

Supply each API and Worker with its own complete configuration. The API project's
`appsettings.json` does **not** provision the separate Worker. Align the editable
defaults, effective IHF phrase language, lock list, catalog version and expected
inventory on every process, even for an API-only or worker-only consumer. Restart
the affected processes after changing deployment inputs.

For one combined API with background services, these example environment values
enforce the inherited pass mark. The value in the lock list is a canonical key.

```text
Hosting__Mode=All
State__Mode=Local
ScoreConfiguration__PassingPercentage=85
ApplicationSettings__LockedKeys__0=ScoreConfiguration:PassingPercentage
ApplicationSettings__ExpectedHosts__0=All
```

For two API instances and two Workers, set `Hosting__Mode=Api` on each API and
`Hosting__Mode=Worker` on each Worker. Use these same entries on all four processes
alongside the [shared state configuration](CONFIGURATION.md#hosting-mode-and-shared-state)
and [shared protection keys](SECURITY.md#data-protection-key-ring).

```text
State__Mode=Shared
ApplicationSettings__ExpectedHosts__0=Api
ApplicationSettings__ExpectedHosts__1=Api
ApplicationSettings__ExpectedHosts__2=Worker
ApplicationSettings__ExpectedHosts__3=Worker
PublicationDefaults__Session__Review=Manual
ApplicationSettings__LockedKeys__0=PublicationDefaults:Session:Review
```

Use zero-based contiguous arrays with one name per element. A lock may also use the
corresponding `SettingId` name, such as `SessionReview`. Case is ignored. Avoid
duplicate targets, wildcards, groups, unknown keys and read-only entries. Invalid
lists fail startup. Check every provider index when removing list elements because a
lower-priority provider can still supply an index.

With no inventory supplied, a combined host expects one `All` and a split host
expects one `Api` and one `Worker`. Declare one role per instance when scaling.
Combined inventories contain only `All`. Split inventories require both `Api` and
`Worker`. Use Shared state for scale-out. Compare with the independent deployment
inventory whenever scaling or replacing hosts.

## When changes take effect

A settings-dependent operation reads a committed snapshot from the primary database
and keeps it for that operation. Each job gets its own snapshot, even in one batch.
Staff streams and mail handoffs check current feature availability again.

| Live change | Effect |
| --- | --- |
| Feature toggles | Restrict the next eligible action under its existing permissions. Pausing an email category affects provider handoff. See [dependencies and protected work](FEATURE-TOGGLES.md). |
| Start window | Seed new relative windows in whole seconds from opening. Deployment format is `d.hh:mm:ss`. Explicit deadlines, confirmed schedules, timers, grace and extensions stay fixed. |
| Scoring | Use the inclusive pass mark. Each wrong selection and missed correct answer costs 0 or 1 point. With zero wrong-selection penalty, selecting everything must score zero. Negative scoring needs at least one penalty. Correct selections are fixed at +1. |
| Publication | Validate the score and answer pair together for the chosen scope. Confirmed policies keep revision 1. Editing defaults cannot publish or withdraw results. |
| Enabled languages | Choose an ordered, unique, nonempty subset of `en`, `nl`, `fr`, `de` including the effective IHF phrase language. New app loads and newly rendered mail, reports and exports use the selection. Open exams keep their language and timer. |
| Automatic result email delay | Calculate new delivery due times from release in minutes. A delay change invalidates a manual release preview. Existing intents keep their due times through retries, restart and coalescing. Explicit sends still require eligible released content. |

Use the following deployment mode names. A blank deployment entry is invalid.
Omit the key to inherit the built-in choice.

| Scope | Allowed score and answer choices | Built-in score / answers |
| --- | --- | --- |
| Standalone | `Immediate` score with `Immediate` or `Manual` review, or both `Manual` | `Immediate` / `Manual` |
| Session | `Immediate`, `Manual` or `SessionClose` score with `Manual` or `SessionClose` review | `Immediate` / `SessionClose` |

Answers always require the score first or together. Session answers also require
closure. Check the [release matrix](../README.md#publishing-results) before changing
either mode. Confirmation freezes a new exam's policies. Session additions and failed
entry retries inherit the sitting's policies, even if every initial entry failed.

An absent or empty inherited language list uses the deployment fallback. A configured
phrase language missing from the inherited list resolves to the first enabled language.
Changing that upstream language requires a coordinated deployment. Keep the underlying
deployment language order stable while approval notifications may retry so their
delivery identity remains stable.

### Worker activation

Polling interval and batch size are captured once by each Worker or combined All
process. Shorter polling increases database traffic. Larger batches increase work
claimed per pass and may delay other jobs. Check queue age, throughput and lease
duration under representative load. The [matrix](#configuration-matrix) bounds new
and stored overrides. Existing positive inherited values can exceed those bounds.
Retry limits, cleanup and claim duration stay under deployment control.

1. Check the requested values and the count of workers using **both**. A pending
   restart means the desired values have been saved. An API-only restart cannot
   activate them.
2. Restart Workers or combined hosts in a controlled sequence. Use **Refresh**.
   Mixed values or some workers matching indicate partial adoption. Continue
   until all expected workers report both values and host coverage is verified.
   The page cannot restart a process.
3. Each normal process reports at startup and every 30 seconds. Updates have a
   five-second timeout. Reports expire after 90 seconds. Missing or surplus roles,
   mismatched baselines or catalog versions, and inconsistent clocks can pause edits.
   Allow at least two matching observations spanning 30 seconds for every instance
   after restoring coverage. Repeated page refreshes cannot replace heartbeats.
   Verify each direct endpoint and the operator's process inventory separately.
   Aggregate counts alone cannot identify an absent instance.

## Configuration matrix

The [catalog](../RefTestManagement.Application/Settings/SettingCatalog.cs) identifies
the consumer of each key. `Both` covers API and Worker. A combined host runs both.
Numeric editor limits are inclusive whole numbers. Deployment settings use the
[configuration reference](CONFIGURATION.md) for type and validation rules.

| Access | Owner and action |
| --- | --- |
| Live | Settings editor, subject to locks and the application boundaries above. |
| Restart | Settings editor saves the request. The operator rolls out worker restarts. |
| Fixed | Application invariant. Correct answers must earn one point. |
| Deploy | Operator controls validated startup configuration and coordinates restarts. |
| Status | Operator checks restricted infrastructure or policy configuration externally. The page shows guidance only. |
| Secret | Credential owner verifies and rotates through the deployment secret provider. The page cannot verify or display the value. |
| Impact | Deployment owner obtains the appropriate impact review before changing the setting. |

| Configuration key | Access | Consumer | Editor input |
| --- | --- | --- | --- |
| `LanguageConfiguration:EnabledLanguages` | Live | Both | Languages |
| `LanguageConfiguration:DefaultPhraseLanguage` | Deploy | Both | — |
| `ScoreConfiguration:PassingPercentage` | Live | Api | 0–100 percent |
| `ScoreConfiguration:Correct` | Fixed | Api | — |
| `ScoreConfiguration:InCorrect` | Live | Api | -1–0 points |
| `ScoreConfiguration:NotAnswered` | Live | Api | -1–0 points |
| `ScoreConfiguration:NegativeScore` | Live | Api | Boolean |
| `ScoreConfiguration:PenalizeGuessingStrategy` | Live | Api | Boolean |
| `RefTestExpirationConfiguration:ExpirationIfNotStarted` | Live | Api | 1–315360000 seconds |
| `RefTestExpirationConfiguration:StartupDelaySeconds` | Deploy | Worker | — |
| `RefTestExpirationConfiguration:ExpirationCheckIntervalMinutes` | Deploy | Worker | — |
| `EmailConfiguration:ScheduledDelayMinutes` | Live | Both | 0–2147483647 minutes |
| `EmailConfiguration:BaseUrl` | Status | Both | — |
| `EmailConfiguration:LogoBaseUrl` | Status | Both | — |
| `EmailConfiguration:BrevoApiUrl` | Status | Both | — |
| `EmailTrust:ApplicationOrigin` | Status | Both | — |
| `EmailTrust:LogoOrigin` | Status | Both | — |
| `EmailConfiguration:FromEmail` | Status | Both | — |
| `EmailConfiguration:FromName` | Status | Both | — |
| `EmailConfiguration:BrevoApiKey` | Secret | Both | — |
| `RulesQuestions:Url` | Status | Both | — |
| `ReportConfiguration:RecipientEmails` | Impact | Both | — |
| `BackgroundJobConfiguration:PollingIntervalSeconds` | Restart | Worker | 1–60 seconds |
| `BackgroundJobConfiguration:BatchSize` | Restart | Worker | 1–100 jobs |
| `BackgroundJobConfiguration:StartupDelaySeconds` | Deploy | Worker | — |
| `BackgroundJobConfiguration:LockDurationMinutes` | Deploy | Worker | — |
| `BackgroundJobConfiguration:MaxAttempts` | Deploy | Worker | — |
| `BackgroundJobConfiguration:EnableCleanup` | Impact | Worker | — |
| `BackgroundJobConfiguration:CleanupIntervalHours` | Impact | Worker | — |
| `BackgroundJobConfiguration:RetainCompletedJobsDays` | Impact | Worker | — |
| `BackgroundJobConfiguration:RetainFailedJobsDays` | Impact | Worker | — |
| `PrivacyConfiguration:ControllerName` | Impact | Both | — |
| `PrivacyConfiguration:ControllerAddress` | Impact | Both | — |
| `PrivacyConfiguration:ContactEmail` | Impact | Both | — |
| `PrivacyConfiguration:NoticeVersion` | Impact | Both | — |
| `PrivacyConfiguration:NoticeEffectiveDate` | Impact | Both | — |
| `PrivacyConfiguration:RetentionYears` | Impact | Both | — |
| `PrivacyChallengeConfiguration:PrivacyChallengeKeyLifetimeHours` | Status | Both | — |
| `PrivacyChallengeConfiguration:RateLimitWindowSeconds` | Status | Both | — |
| `PrivacyChallengeConfiguration:RequestRateLimitPermitLimit` | Status | Both | — |
| `PrivacyChallengeConfiguration:ConfirmationRateLimitPermitLimit` | Status | Both | — |
| `PrivacyChallengeConfiguration:CleanupIntervalMinutes` | Status | Both | — |
| `PrivacyChallengeConfiguration:RateLimitBackend` | Status | Both | — |
| `PrivacyChallengeConfiguration:HmacSecret` | Secret | Both | — |
| `AuditLogConfiguration:EnableCleanup` | Impact | Both | — |
| `AuditLogConfiguration:CleanupIntervalHours` | Impact | Both | — |
| `AuditLogConfiguration:RetentionDays` | Impact | Both | — |
| `Hosting:Mode` | Deploy | Both | — |
| `Hosting:Provider` | Deploy | Both | — |
| `State:Mode` | Deploy | Both | — |
| `DatabaseProvider` | Deploy | Both | — |
| `ConnectionStrings:RefTestManagement` | Secret | Both | — |
| `RedisConfiguration:Endpoint` | Secret | Both | — |
| `RedisConfiguration:AuthenticationMode` | Status | Both | — |
| `Azure:KeyVault:DataProtectionKeyIdentifier` | Status | Both | — |
| `Azure:KeyVault:ManagedIdentityClientId` | Status | Both | — |
| `Azure:Redis:ManagedIdentityClientId` | Status | Both | — |
| `Identity:Provider` | Deploy | Both | — |
| `Identity:PermissionCacheSeconds` | Status | Both | — |
| `Identity:LivePermissionTimeoutSeconds` | Status | Both | — |
| `Identity:Auth0:Domain` | Status | Both | — |
| `Identity:Auth0:ClientId` | Status | Both | — |
| `Identity:Auth0:Audience` | Status | Both | — |
| `Identity:Auth0:ManagementClientId` | Status | Both | — |
| `Identity:Auth0:ClientSecret` | Secret | Both | — |
| `Identity:Auth0:ManagementClientSecret` | Secret | Both | — |
| `Identity:Keycloak:Authority` | Status | Both | — |
| `Identity:Keycloak:ClientId` | Status | Both | — |
| `Identity:Keycloak:Audience` | Status | Both | — |
| `Identity:Keycloak:AdminClientId` | Status | Both | — |
| `Identity:Keycloak:ClientSecret` | Secret | Both | — |
| `Identity:Keycloak:AdminClientSecret` | Secret | Both | — |
| `GraphQlLimitsConfiguration:EnforceCostLimits` | Status | Api | — |
| `GraphQlLimitsConfiguration:MaxFieldCost` | Status | Api | — |
| `GraphQlLimitsConfiguration:MaxTypeCost` | Status | Api | — |
| `GraphQlLimitsConfiguration:MaxExecutionDepth` | Status | Api | — |
| `GraphQlLimitsConfiguration:AllowIntrospection` | Status | Api | — |
| `GraphQlLimitsConfiguration:EnableRateLimiting` | Status | Api | — |
| `GraphQlLimitsConfiguration:RateLimitPermitLimit` | Status | Api | — |
| `GraphQlLimitsConfiguration:RateLimitWindowSeconds` | Status | Api | — |
| `GraphQlLimitsConfiguration:RateLimitQueueLimit` | Status | Api | — |
| `ForwardedHeadersConfiguration:ForwardLimit` | Status | Api | — |
| `ForwardedHeadersConfiguration:TrustedClientIpHeaders` | Status | Api | — |
| `ForwardedHeadersConfiguration:KnownProxies` | Status | Api | — |
| `ForwardedHeadersConfiguration:KnownNetworks` | Status | Api | — |
| `ForwardedHeadersConfiguration:AllowUnsafeRateLimitingWithoutTrustedForwarders` | Status | Api | — |
| `AllowedHosts` | Status | Api | — |
| `Logging:LogLevel:Default` | Status | Both | — |
| `Logging:LogLevel:Microsoft.AspNetCore` | Status | Both | — |
| `PublicationDefaults:Standalone:Score` | Live | Api | Publication |
| `PublicationDefaults:Standalone:Review` | Live | Api | Publication |
| `PublicationDefaults:Session:Score` | Live | Api | Publication |
| `PublicationDefaults:Session:Review` | Live | Api | Publication |
| `ApplicationSettings:LockedKeys` | Deploy | Both | — |
| `ApplicationSettings:ExpectedHosts` | Deploy | Both | — |
| `Features:CreateStandalone` | Live | Both | Boolean |
| `Features:CreateBatch` | Live | Both | Boolean |
| `Features:CreateSessions` | Live | Both | Boolean |
| `Features:AddSessionEntries` | Live | Both | Boolean |
| `Features:SubmitForApproval` | Live | Both | Boolean |
| `Features:PasteParticipants` | Live | Both | Boolean |
| `Features:SuggestTitles` | Live | Both | Boolean |
| `Features:SearchQuestions` | Live | Both | Boolean |
| `Features:LookupQuestions` | Live | Both | Boolean |
| `Features:PasteQuestions` | Live | Both | Boolean |
| `Features:ChooseQuestions` | Live | Both | Boolean |
| `Features:IndividualDraw` | Live | Both | Boolean |
| `Features:RedrawQuestions` | Live | Both | Boolean |
| `Features:CustomWindows` | Live | Both | Boolean |
| `Features:CustomScoring` | Live | Both | Boolean |
| `Features:CustomPublication` | Live | Both | Boolean |
| `Features:ChangeConfiguration` | Live | Both | Boolean |
| `Features:ChangeNotifications` | Live | Both | Boolean |
| `Features:MoveAttemptWindow` | Live | Both | Boolean |
| `Features:MoveSessionWindow` | Live | Both | Boolean |
| `Features:GrantExtraTime` | Live | Both | Boolean |
| `Features:RotateLink` | Live | Both | Boolean |
| `Features:SoftReset` | Live | Both | Boolean |
| `Features:HardReset` | Live | Both | Boolean |
| `Features:Revive` | Live | Both | Boolean |
| `Features:DeleteTests` | Live | Both | Boolean |
| `Features:BulkActions` | Live | Both | Boolean |
| `Features:StaffQuestionReview` | Live | Both | Boolean |
| `Features:StaffLiveUpdates` | Live | Both | Boolean |
| `Features:AuditBrowser` | Live | Both | Boolean |
| `Features:ColumnPreferences` | Live | Both | Boolean |
| `Features:NewAutoInvitations` | Live | Both | Boolean |
| `Features:RequestInvitations` | Live | Both | Boolean |
| `Features:DispatchInvitations` | Live | Both | Boolean |
| `Features:NewAutoResults` | Live | Both | Boolean |
| `Features:RequestResults` | Live | Both | Boolean |
| `Features:DispatchResults` | Live | Both | Boolean |
| `Features:NotifyApprovers` | Live | Both | Boolean |
| `Features:DispatchApproverNotices` | Live | Both | Boolean |
| `Features:NotifyDecisions` | Live | Both | Boolean |
| `Features:DispatchDecisionNotices` | Live | Both | Boolean |
| `Features:RequestReports` | Live | Both | Boolean |
| `Features:ReportPdf` | Live | Both | Boolean |
| `Features:ReportExcel` | Live | Both | Boolean |
| `Features:DispatchReports` | Live | Both | Boolean |
| `Features:Templates` | Live | Both | Boolean |
| `Features:ManageParticipantGroups` | Live | Both | Boolean |
| `Features:ImportParticipantGroups` | Live | Both | Boolean |

### Impact and protected configuration

- **Privacy** · Have the responsible privacy contact approve controller details,
  notice text, version and effective date together. Test each locale and verify the
  consent and export workflows. Assess retention against the affected population
  and pending erasure or export requests before shortening it. Follow the
  [notice publication checks](#privacy-notice-publication) for any change.
- **Cleanup** · Review the next audit and job cleanup runs, evidence requirements,
  recovery window, affected counts and available backups. Redaction or removal may
  be irreversible. Rehearse on isolated data.
- **Reports** · Verify the approved recipient list through a restricted channel,
  inspect queued deliveries and check the disclosure rules before any change.
  Configure [the same list](CONFIGURATION.md#reportconfiguration) on APIs and Workers.
  Keep addresses and recipient counts out of settings reports.
- **Infrastructure** · Verify the selected identity provider, database, Redis,
  key protection, email provider and IHF client through the operator's secret
  references, role assignments, startup validation and authorized health checks.
  Confirm each process can resolve its required inputs. Use isolated test sinks
  in rehearsal. Record pass or fail without printing provider configuration,
  tokens, connection strings or endpoint details. Rotate the Brevo API key in
  the deployment secret provider and restart affected consumers.
- **Outside the catalog** · Framework bindings, environment names, launch profiles,
  migration switches and secret-provider setup remain deployment procedures.
  The settings API cannot enumerate arbitrary configuration paths.

### Privacy notice publication

All six `PrivacyConfiguration` entries stay **Impact** for API and Worker.
The settings page provides guidance only. The deployment values and the four
bundled translations supply the candidate for
[operator review and publication](CONFIGURATION.md#publishing-a-privacy-notice).
The shared archive supplies the public text and the edition eligible for a new
exam start. Editing environment variables, changing enabled exam languages,
restarting a host or resetting a settings override cannot publish an edition.

Before activation, check both the current and scheduled editions against the
approved deployment record. Compare the public controller, address and mailbox
with the actual contact arrangements. Compare the disclosed retention period
with the Worker configuration and erasure schedule. Publishing text does not
reconfigure processing. A host-local version can differ from the current public
version during staging. Verify the effective date and actual processing before
classifying a difference as expected.

Report unexplained differences privately to the controller and operator.
Follow the [cutover and recovery procedure](DEPLOYMENT.md#privacy-notice-cutover)
before opening new starts. Never overwrite an archived edition to fix a mismatch.
Future settings work (#931) must require explicit authority to publish and
preserve the review and activation steps.

## Rollout and verification

1. Confirm a tested backup and restore, matching role configurations, accurate clocks,
   host counts and locks. Withhold edit access, including broad wildcard access.
   Rehearse on isolated data with synthetic exams and captured mail.
2. Run the existing [migration-only command](CONFIGURATION.md#applying-migrations)
   once with the selected provider and database before starting the new versions.
   `AddApplicationSettings` adds `ApplicationSettings`, `SettingsHostObservations`
   and a last-seen index on SQLite, SQL Server, PostgreSQL and MySQL. The clean
   rollout requires no exam imports, resets or settings adoption command. Apply
   `AddFeatureDeliveryControls`, [`AddRefTestTemplates`](CONFIGURATION.md#shared-reftest-templates-migration)
   and [`AddParticipantGroups`](CONFIGURATION.md#participant-groups-migration)
   as part of the same migration run and follow the
   [feature cutover](DEPLOYMENT.md#feature-toggle-cutover) before starting senders.
3. Start matching API and Worker versions. Verify normal readiness, active counts
   and compatible inherited values on each direct endpoint. On first installation
   expect revision zero, no overrides and the effective deployment defaults.
   Resolve drift and verify [worker activation](#worker-activation) before editing.
4. Grant view separately, then grant edit to approved operators. At a quiet time
   test a reviewed low-impact override, verify a fresh read and its audit event,
   then restore inheritance and verify the new revision. For example, on a clean
   installation with no pending results, use a small result delay and restore it
   before accepting exams.
5. On the rehearsal installation test an old draft, a new exam, a roster retry and
   an existing queued delivery. Compare deadlines, grading, disclosure and delivery
   times before and after the edit. Test concurrent saves, loss of a response,
   a lock and restart, a missing host and a rolling worker restart. Record versions,
   revision numbers, role counts and aggregate outcomes only.

## Recovery

| Symptom | Action |
| --- | --- |
| Wrong effective value | Review a restore or reapply the previous approved value. Verify every affected process, including any required restart. |
| Editor unavailable, store healthy | Set the desired inherited values and explicit locks on all processes. Validate the entire combination, restart and verify fresh reads and worker adoption. Check for masked saved values before unlocking. Schedule a controlled unlock and reviewed reset if needed. |
| Invalid deployment or drift | Keep incompatible processes out of service. Align the defaults, phrase language, catalog, lock and inventory inputs. Correct clock skew and check database access. Restore missing roles or fix an intentional scale change. Wait for fresh matching reports. |
| Unavailable or corrupt store | Suspend settings changes and affected new work. Check migrations and primary database access. A deployment lock still needs a readable store. Repair access or follow the isolated restore procedure below. |
| Pending result email | Check aggregate outstanding work and the [publication recovery guide](DEPLOYMENT.md#publication-monitoring-and-recovery). Never resend an uncertain delivery to test recovery. |
| Held, partially delivered or invalidated mail | Check current dispatch settings, original eligibility and the [delivery recovery guide](FEATURE-TOGGLES.md#resolve-a-partial-or-uncertain-send). Keep accepted work out of retries. |

**Store recovery.** Preserve a restricted incident backup first. Restore a known-good
database copy in isolation. Validate the settings format, revision, override set,
audit history and current deployment inputs with a matching binary. Reconcile
later committed changes against audit records. Have the database owner recover
only the verified settings state under the approved restore procedure with writes
paused. Preserve revision monotonicity and the audit trail. Keep existing exams,
jobs and disclosures intact. Let hosts renew their own observations. If the state
cannot be reconciled, keep affected work paused and escalate. Do not edit the
serialized payload by hand or replay a stale database over live exams.

**Settings read outage.** A new confirmation can return `SETTINGS_UNAVAILABLE`.
Recheck the defaults after recovery. Existing exam timers and saved rules survive.
When completion can commit but an automatic result email cannot be planned,
a version 3 planning job records identifiers for later processing. It cannot send.
On recovery the worker rechecks eligibility and existing intents, then uses the
original release instant and the first verified delay for any new intent. Existing
due times win. If the whole write failed, verify completion before assuming success.

**Binary rollback.** Apply the [feature compatibility checks](DEPLOYMENT.md#feature-recovery-and-rollback)
and [group privacy checks](DEPLOYMENT.md#participant-group-rollback) before downgrading.
Pause new writes and delivery planning. Drain outstanding
version 3 planning jobs with compatible workers and reconcile remaining delivery
intents. Verify final job states. Before moving back, supply equivalent deployment
values and confirm that the previous binary can preserve every timing, disclosure
and delivery commitment. Stop if it cannot. Versions predating application settings ignore saved overrides
and cannot process version 3 jobs. Keep the additive schema and audit history.
A schema downgrade drops both settings tables and belongs only in a disposable
rehearsal. Prefer recovery on the compatible version when in doubt.

## Extending the workflow

**Templates ([#896](https://github.com/handballbelgium-referees/ref-test-management/issues/896)).**
The [shared library](REFTEST-TEMPLATES.md) starts off. Enable
`Features:Templates` under **Creation and participants** only after all hosts
agree on catalog version 4 and the [rollout checks](DEPLOYMENT.md#shared-template-rollout) pass.
Restoring inheritance removes the saved choice and follows `Features__Templates`
when supplied, otherwise the library closes. Disabling it retains saved templates,
confirmed policies and queued work.

With `ref-tests:create`, query `examCreationDefaults(inSession)` for that scope.
Use current validity, scoring, publication choices and marker in the new draft.
Store only deliberate scoring and publication overrides in the template. Pass `expectedCreationMarker`
at confirmation. On `CREATION_DEFAULTS_STALE`, reload the defaults and review
the draft again. Replay an interrupted session request with its original request
ID and unchanged input. Existing session and override permissions still apply.
Templates need no settings access or administrative metadata.

**Participant groups ([#898](https://github.com/handballbelgium-referees/ref-test-management/issues/898)).**
The two [group controls](FEATURE-TOGGLES.md#participant-groups) are independent. Both default
off. Review the [privacy requirements](PRIVACY.md#reusable-participant-groups) first. Use
`Features__ManageParticipantGroups` for staff maintenance and `Features__ImportParticipantGroups`
for the new-exam picker. The respective lock keys are `Features:ManageParticipantGroups` and
`Features:ImportParticipantGroups`. Restoring inheritance follows the deployment choice, then
the disabled default. Require agreement on catalog version 4 before saving overrides.
Never send either key to an older host. Keep edits closed during catalog drift and
reload the settings page after all hosts agree. Follow the [staged rollout](DEPLOYMENT.md#participant-group-rollout)
before storing contacts. Disable both to close optional access while leaving expiry
and privacy requests operational.

**[Feature toggles](FEATURE-TOGGLES.md).**
Register the capability in `FeatureCatalog` when its implementation ships. The original
45 switches inherit `true` unless explicitly configured. Start future optional features
with `false` until an authorized editor enables them. Document and test each essential
workflow that must remain available.

For each existing or future capability, define the owner, safe default, dependencies,
activation boundary and retirement criteria. Add its typed ID, binding, validation,
effective value and impact mapping. Register localized controls in the shared group
renderer on this page. Reuse locks, preview, reset, authorization, audit and rollout.
Enforce the capability in the server operation and worker as appropriate, including
direct requests. Preserve permission checks, consent, timing, publication gates and
commitments already made to participants.

Test both states, unavailable settings, dependency conflicts, mixed revisions, active
exams, queued work and rollback. Exercise the same search and reviewed save flow as
the [test-only Boolean group](../RefTestManagement.Ui/src/app/settings/settings-workflow.spec.ts).
Use a reviewed reset or coordinated lock to restore a verified safe default. Retire
a switch only after consumers, outstanding jobs, stored overrides and deployment
locks have been reconciled.
