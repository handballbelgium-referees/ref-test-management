# Framework compatibility

The portable runtime is vendored from [the template](https://github.com/KristofGilis/ai-enterprise-template) at the revision in [the lock](../framework.lock.json). Only core JavaScript and JSON are shared. [The profile](../project.json) is project-owned. Root AGENTS.md, the delivery plan template, audit report template, existing approval policy and provider ownership checks remain authoritative.

For a reviewed upgrade, compare the pinned files against the target revision, check local drift first, copy approved core resources, regenerate LF-normalized SHA-256 hashes and rerun both Node suites. Never run the generic starter installer over this checkout. Roll back core files and lock together.

Use `node .ai/core/control.mjs route codex cli "change consent" RefTestManagement.Ui/src/app` and inspect the resulting owner, risk, checks and reviewers. Substitute claude or github-copilot and the actual host surface. Keywords and paths are suggestions. For mixed work split packages by owner and retain every applicable review requirement. Unknowns require investigation. No credentials, host API or automatic dispatch are involved.

## Reviewed 2.6.0 integration

The lock pins the reviewed local template commit. Verify that the exact object is accessible before distributing this integration. The imported modules cover classification, routing, progress, acceptance and manual handoff. Compare all 14 resources with the locked revision, including unchanged modules. The reporting path and two critical cases are project-owned additions. Recheck the AI framework plan and anonymous CSV planning cases, all role contracts, adapter synchronization and both Node suites. No benchmark admission follows from an upgrade.

Retain the prior lock and matching core snapshot for authorized recovery. Reconcile dependent profile changes, rerun checks and preserve unrelated edits. Never substitute a branch tip for a missing object.

## Reviewed 2.7.0 integration

The lock pins the locally reviewed template commit c04ca7497137f9f6250b1f9726747d2c9fc60a7e. Three shared modules changed (route, control and packet). Verify all 14 resources, both regression suites, adapter synchronization and the role and capability limits before relying on the integration. The commit must be accessible before distribution.

The project can opt in to Level 2 through `selectionBenchmarks`. Older clients can ignore this property, including withdrawal entries. Before a downgrade, reconcile exclusions, remove only the approved new records and restore the corresponding core snapshot and lock together under separate rollback authority. Preserve the project-owned configuration and preceding remediation changes.

## Reviewed 2.8.0 integration

The previous lock pinned local template commit a1505277a62dc47f245fd4a6395ee2381ebd39e5.
The five updated resources cover acceptance, classification, control, model
routing and scenarios. Compare the bytes and normalized hashes of all 14
resources against that exact object before distribution. Confirm the revision
is accessible to recipients and the consuming changes have been reviewed.

Preserve prior decisions, withdrawals and grades. The current record uses
explicit risk, review lists and linked recovery attempts. A 2.7.0 reader
expects a single review decision and cannot enforce the full list. Reconcile
the original decisions manually when comparing versions. Never downgrade a
current record to obtain approval.

## Reviewed 2.9.0 integration

The lock pins local template commit c902f6f01ce31cfd7d7390e36256cce738acd5e1.
Six resources changed across classification, routing, progress, packets,
scenarios and acceptance. Verify all 14 files against that exact object and
confirm recipient access before distribution. Keep the project profile and
existing benchmark evidence intact. Recheck both Node suites and adapter sync.

Older readers can omit independent duties when specialties overlap and
cannot enforce the current recovery history checks. Compare earlier evidence
manually. Any authorized restoration must restore the matching lock and core
together while preserving local work and the original review record.

## Reviewed 2.10.0 integration

The lock pins local template commit 1b27d1f5259668f2dbcf1f13218817ef98378b92.
Classification, routing, control, scenarios and installed acceptance changed.
Verify all 14 resources against the upstream commit and lock before distribution.
Recipients need access to the commit. The profile, original measurements and
provider adapters remain project-owned and unchanged by this integration.

Version 2.9.0 cannot verify the schema 2 declaration of no recovery or the new
primary review contract. Preserve historical evidence and reconcile the native
record independently. Restore only with separate authority, keeping the lock
and corresponding runtime together.
