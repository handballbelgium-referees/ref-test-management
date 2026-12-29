# RefTest coordinator guide

Use [the existing intake](../templates/issue.md), [plan](../../.agents/skills/deliver/plan-template.md) and [handoff](../templates/handoff.md). The [compatibility guide](compatibility.md) explains the core pin. [Model evidence](models.md) and [baseline](baseline.md) are separate from approval.

| Question | Authoritative reference | Refresh trigger |
|---|---|---|
| Which layer owns a change? | [Solution](../../RefTestManagement.slnx), [structure](../../docs/PROJECT-STRUCTURE.md), [routing](../project.json) | Project added, split or renamed |
| What must be protected? | [Permissions](../../docs/SECURITY.md), [privacy](../../docs/PRIVACY.md) | Claim, participant, retention or log change |
| How do jobs, state and deployments interact? | [Configuration](../../docs/CONFIGURATION.md), [deployment](../../docs/DEPLOYMENT.md) | Provider, migration, worker or hosting change |
| Which checks apply? | [Root contract](../../AGENTS.md), [PR workflow](../../.github/workflows/pr.yml) | Build, tool or quality gate change |

## Handoff and progress

Use **Prepare AI handoff** only on a trusted, authorized revision. The manual workflow accepts a numeric issue or work item ID, package position such as `2/5`, status, execution host, surface and project tags. Look up tags with `node .ai/core/control.mjs list`. Put the primary tag first. Never paste prompts, participant data, secrets or approval text into GitHub inputs. Use the local route command to classify a sanitized description first.

Each dispatch records a progress snapshot in the Actions summary and a seven-day JSON artifact. Match work item and revision to the trusted plan. A blocked report stops the package. Verify checks and review before advancing past a completion report. The workflow never launches a provider, changes an issue or approves work. The original plan, evidence and approvals stay in the trusted session. GitHub requires the workflow on the default branch for manual dispatch.

Preview a snapshot locally without publishing it.

```sh
PROVIDER=codex SURFACE=cli TASK="review privacy ui" WORK_ITEM=42 PACKAGE=2/5 STATUS=pending GITHUB_SHA="$(git rev-parse HEAD)" node .ai/core/packet.mjs .ai/project.json
```

```sh
node .ai/core/control.mjs handoff claude cli "update Keycloak authentication"
node .ai/core/control.mjs progress /path/to/private-session-record.json
node .ai/core/control.mjs doctor
```

The optional private record contains version, baseline, approvalReference and packages in dependency order. Each package includes id, a single string owner, exact repository-relative files, after (prior IDs), status (pending, blocked or verified). A verified record needs a nonblank approval reference, acceptance and review text and a checks array with result pass and nonblank evidence for every check. This verifies shape and sequence only. Confirm the trusted original and compare the actual checkout. Keep GitHub progress changes separately authorized.

When a defect recurs, propose a focused fixture and a correction to its authoritative source. Recheck the relevant rows above and document the revision, limitation and evidence. Do not copy previous reports as current facts.

## Browser acceptance for staff drafting

Build the production Angular bundle in `RefTestManagement.Ui` with `npm run build -- --configuration production`. From the repository root run `node scripts/check-staff-assistant.cjs` with Playwright available to Node and Chromium installed. Use `CHROMIUM_PATH` to select a system Chromium. For an isolated Linux test environment with Chromium and no local Playwright, install the test runner outside the project after setup approval.

```sh
runner=$(mktemp -d)
npm install --prefix "$runner" --ignore-scripts --no-audit --no-fund playwright@1.62.1
NODE_PATH="$runner/node_modules" CHROMIUM_PATH=/usr/bin/chromium node scripts/check-staff-assistant.cjs
```

The test intercepts the application requests and supplies synthetic responses. It uses no staff account, API server or real clipboard. It checks all eight localized drafts, exact copy output, restricted fields, keyboard opening and panel width at 390 and 1280 pixels, plus disabled and unauthorized states. Run the server authorization suite separately. Do not infer identity-provider behavior or full accessibility conformance from this test.

## Private evidence continuity

Use a restricted store outside every checkout. Never put private evidence in an artifact, issue or public packet. Keep the original submissions in the authorized source. Save only redacted references, grades, limitations and dispositions. Exclude transcripts, credentials, personal data and approval quotations. Apply the owner's retention and access policy.

- index.json binds the programme, baseline, resource list and next package.
- events.jsonl preserves ordered failures and later attempts as separate entries.
- benchmark-evidence.json keeps original trial references, dates, grades and identity limitations.
- review-index.json locates independent submissions, objections and rechecks.
- verification-summary.json records dependencies, checks, outcomes and unavailable evidence.

At transfer verify access, reconcile event order and unique trial references, then reconstruct the first unverified package from dependencies. Stop on contradictions or missing mandatory evidence. Verify original authority and current checkout separately. Local files alone provide no durable or tamper-proof record.

### Dispatch privacy

Obtain separate dispatch authority for the trusted revision. GitHub can retain inputs before validation even on a rejected run. Use only registered tags and numeric identifiers. Keep prompts, secrets, personal data and approval evidence out of all fields. Validate locally first. Seven days applies only to the artifact. Inputs, logs and run summaries follow separate platform retention rules. If private content enters a dispatch, stop, record a redacted incident reference and escalate to the responsible administrator. Never repeat the payload.

### Explicit progress scope

Use access = read-only with writePaths = [] for inspection. List every inspected file in files. Only conversation-only work can use files = []. For access = approved-write the owner must have a writable contract and writePaths must be a nonempty subset of files. Use unique, concrete repository-relative paths. Neither record grants authority. Verify the approved plan, actual owner and file boundaries separately. Legacy records without access retain nonempty files and may omit writePaths or use an empty array.

### Failure recovery and escalation

1. Preserve the original failure, exact safe check, baseline and redacted evidence. Distinguish an unavailable environment from a product defect. Record each rerun separately, including changed conditions. Never replace the first result.
2. Pause dependent work. A material change to paths, risk, dependencies or acceptance criteria requires a revised plan and explicit approval. Escalate sensitive evidence privately. Never expand access for diagnosis.
3. Preserve conflicting submissions independently. Compare each claim to the same revision and reproduce it safely. Record severity by demonstrated impact and confidence by evidence quality. A serious consequence with weak evidence needs investigation. A majority vote cannot clear a blocking objection.
4. Correct an in-scope defect once under existing authority, repeat the affected checks and obtain independent re-review. Escalate persistent failures, unavailable mandatory checks and unresolved conflicts. Keep dependents pending.
5. Restoration needs separate authority for the exact target and operation. Git permissions are separate. Preserve unrelated edits and record the recovery history, verification and residual risk before resuming.

### Current framework records

Declare risk and access before work. Treat historical-only results as a request
to verify the original evidence. For R3/R4 list requiredReviews and obtain one
independent accepted decision in reviews per requested role. Keep previous
submissions in priorReviews with submissionReference and resolutionReference.
Resolve unresolvedObjections before completion. Compare the actual route with
the approved scope. Briefs separate generalChecks from possibleChecks for
owned and consulted topics. Delivery and refactor hints cannot authorize work.

When recovering, set recoveryRequired to true. Use the attempts format in the
pinned template's core/RECORD.md. Retain the first failure and every rerun with
distinct evidence, per-check links, authority and independent review. Escalate
a failed correction before retrying under renewed authority. Restoration needs
a distinct grant for the affected write paths. Reconcile final check evidence
with the last accepted pass. Keep exact approval quotations only in the trusted
native conversation.

### Safety checks in 2.9.0

Check the whole request for restrictions before accepting a writable route.
When intent is ambiguous, investigate read-only. Reconcile all reviewer
duties with the original route. If a specialist owns and reviews the same
topic, assign the review to a different person or context. Supply routeTags
to bind progress to the approved route and check omitted tags manually.

Keep submission references unique. Record a separate resolution for each
earlier objection. A recheck cannot renew a consumed write grant. After a
failed correction, escalate and obtain fresh authority before another write.
Restoration requires both a new action grant and a separate restoration
approval distinct from the plan and all earlier consumed grants for that check.

### Safety checks in 2.10.0

Require recordVersion 2 and current assurance for new work. Include ordered
routeTags, risk at least as high as the route, explicit access and paths,
requiredReviews and a Boolean recoveryRequired for each package. On a
review-first route, record the independent primaryReview against the original
author, then check all additional perspectives. Reconcile native decisions
and grants separately. Preserve prior submissions, objections and failures.

Use false with no attempts only after verifying the original check history.
Otherwise include complete check-local attempts and distinct evidence.
A successful check cannot justify restoration on another check. Preserve
older records for historical reconciliation only. See core/RECORD.md in
the pinned template for the schema. Routes never grant write authority.
