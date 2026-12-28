# RefTest coordinator guide

Use [the existing intake](../templates/issue.md), [plan](../../.agents/skills/deliver/plan-template.md) and [handoff](../templates/handoff.md). The [compatibility guide](compatibility.md) explains the core pin. [Model evidence](models.md) and [baseline](baseline.md) are separate from approval.

| Question | Authoritative reference | Refresh trigger |
|---|---|---|
| Which layer owns a change? | [Solution](../../RefTestManagement.slnx), [structure](../../docs/PROJECT-STRUCTURE.md), [routing](../project.json) | Project added, split or renamed |
| What must be protected? | [Permissions](../../docs/SECURITY.md), [privacy](../../docs/PRIVACY.md) | Claim, participant, retention or log change |
| How do jobs, state and deployments interact? | [Configuration](../../docs/CONFIGURATION.md), [deployment](../../docs/DEPLOYMENT.md) | Provider, migration, worker or hosting change |
| Which checks apply? | [Root contract](../../AGENTS.md), [PR workflow](../../.github/workflows/pr.yml) | Build, tool or quality gate change |

## Handoff and progress

Use the read-only Prepare AI handoff workflow on an authorized revision or run locally with a short sanitized description. Workflow inputs are visible to repository operators. Never include personal data or secrets. Its summary is a routing suggestion. It does not launch a provider, edit an issue or approve a package.

```sh
node .ai/core/control.mjs handoff claude cli "update Keycloak authentication"
node .ai/core/control.mjs progress /path/to/private-session-record.json
node .ai/core/control.mjs doctor
```

The optional private record contains version, baseline, approvalReference and packages in dependency order. Each package includes id, owner, files, after (prior IDs), status (pending, blocked or verified). A verified record also needs acceptance, review and a checks array with result pass and evidence. This verifies shape and sequence only. Confirm the trusted original and compare the actual checkout. Keep GitHub progress changes separately authorized.

When a defect recurs, propose a focused fixture and a correction to its authoritative source. Recheck the relevant rows above and document the revision, limitation and evidence. Do not copy previous reports as current facts.
