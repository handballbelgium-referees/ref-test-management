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
