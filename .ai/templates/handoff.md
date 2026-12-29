# Handoff: {plan / WP / outcome}

## Request and destination

- Source / destination host or role: {values; inline is valid}
- Requested next action: {one bounded task}
- Applicable contract / scope instructions: {AGENTS.md and matching paths}
- Host capabilities and limits: {native approval, skills, separate reviewer, shell, cloud pause; do not assume support}
- Execution provider / agent role: {claude | codex | github-copilot; implementer | auditor | reviewer, or inline}
- Requested model / selection source: {explicit user choice | benchmark | selection-benchmark | catalog | documentation | manual | agent override | provider default | host inheritance, model ID or null}
- Accepted selection / evidence level: {record explicit acceptance separately, Level 2 means runtime unverified, include no private execution IDs}
- Effective model / evidence: {confirmed model ID and host evidence, or unknown/inherited; disclose unsupported or blocked selections}

- Optional Actions snapshot: {work item, run ID, reported position/status and revision, separately checked against trusted records}
- Specialist and risk: {one owner, consulted roles, independent reviewers, risk and task tags}
- Routing evidence: {surface, minimum tier, required capabilities and any manual selection reason}

## Verified baseline

- Repository / branch / HEAD: {values}
- Working-tree changes before work: {paths, ownership, and preserved user edits}
- Current changed/untracked files: {exact list}
- Relevant dependency state: {completed prerequisite WPs and checks}

## Approved plan and work package

- Plan identity, version, and location: {native artifact or authorized path}
- Approver / authority: {trusted user or repository maintainer role}
- Exact approval quote stays only in the trusted native conversation. Use a redacted reference here. Never copy approval text into an evidence file or generated packet.
- Native message/comment reference: {where the receiver can verify it}
- Approval limitations: {what is and is not covered}

### Verbatim approved WP

{Paste the complete approved WP here, including source, size, priority, dependencies, exact file scope, change, acceptance, verification, and risks. Do not replace it with a summary.}

## Side-effect authority

{None by default. Record explicit authorization separately for staging, commits, pushes, branch mutations, issue/PR publication or updates, merge, deployment, and any automatic hosted side effects, with exact target/branch and limits. Assignment alone is insufficient.}

## Completed and remaining work

- Completed: {verified acceptance criteria / WPs}
- Changed files: {paths and concise purpose}
- Remaining: {bounded next steps and dependencies}
- Out of scope / preserved edits: {paths and constraints}

## Validation and review

| Exact command / acceptance check | Result (pass/fail/not run) | Evidence / limitation |
|---|---|---|
| {check} | {result} | {details} |

- Review mode: {Separate read-only reviewer / Self-review (not independent)}
- Review verdict, evidence, and unresolved findings: {reference/details}

## Blockers and safe next action

{Include unavailable tools/checks, changed assumptions, or required revised approval. Do not carry secrets, tokens, or participant data into the handoff.}

The receiver must verify the original approval record and current baseline before writing. A copied handoff is not a trusted approval token. Resume the same verified approved WP without asking for duplicate approval; stop for renewed approval if authority is unverifiable, scope has grown, or user changes invalidate it. Unsupported cloud pause/side-effect requirements must be resolved before dispatch, not worked around.

## Private review trace

- Original author context and scope:
- Requested role and actual reviewing role/context:
- Verified separation from author and supporting host reference:
- Risk and disposition for each required perspective, objections and final sign-off:

Keep this evidence private. Never copy identities into the public handoff packet.

## Private evidence continuity

Use a restricted store outside every checkout. Never put private evidence in an artifact, issue or public packet. Keep the original submissions in the authorized source. Save only redacted references, grades, limitations and dispositions. Exclude transcripts, credentials, personal data and approval quotations. Apply the owner's retention and access policy.

- index.json binds the programme, baseline, resource list and next package.
- events.jsonl preserves ordered failures and later attempts as separate entries.
- benchmark-evidence.json keeps original trial references, dates, grades and identity limitations.
- review-index.json locates independent submissions, objections and rechecks.
- verification-summary.json records dependencies, checks, outcomes and unavailable evidence.

At transfer verify access, reconcile event order and unique trial references, then reconstruct the first unverified package from dependencies. Stop on contradictions or missing mandatory evidence. Verify original authority and current checkout separately. Local files alone provide no durable or tamper-proof record.

## Recovery history

- Original failure, affected criterion, baseline, safe reproduction and redacted reference
- Each rerun, changed conditions, result and separate evidence reference
- Conflicting submissions, original references, impact, severity, confidence and independent resolution
- Scope check covering paths, risk, dependencies and acceptance criteria
- Restoration target and authority, separate Git permissions and preserved edits
- Blocked package, pending dependents, escalation owner, re-review outcome and next permitted action

### Recovery and review reconciliation

- Record requiredReviews, reviews and priorReviews by redacted reference.
- Compare attempts with original failures, unique evidence, authorization,
  predecessor links, review decisions and final passing checks.
- Resolve conflicts and verify any restoration grant separately before resuming.
