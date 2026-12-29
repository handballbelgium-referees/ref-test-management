# Review: {plan / WP / change}

## Context and evidence

- Approved plan/version and WP: {reference}
- Approval reference: {trusted native record}
- Baseline and reviewed HEAD / branch / working-tree state: {values}
- Files / diff reviewed: {exact scope, including relevant untracked files}
- Review mode: {Separate read-only reviewer / Self-review (not independent)}
- Reviewer and limitations: {identity/role; self-review lacks independent context}

## Acceptance and invariant checks

| Criterion | Evidence | Result (pass/fail/not run) |
|---|---|---|
| {WP acceptance criterion} | {current path:line / check} | {result} |
| {Applicable repository invariant} | {evidence or N/A reason} | {result} |

## Findings

{Use one block per actionable finding, or state "No findings in the reviewed scope."}

- ID / title: {identifier and summary}
- Classification / severity / confidence: {defect, risk, documentation gap, or unverified external control; Critical/High/Medium/Low; 1-10 with rationale}
- Evidence: {current path:line and observed fact or safe reproduction}
- Impact: {concrete consequence}
- Minimal recommendation: {bounded correction}
- Resolution / recheck: {open, corrected with evidence, or deferred by explicit decision}

## Verification

| Exact command / check | Run by reviewer or reported by implementer | Result (pass/fail/not run) | Limitations |
|---|---|---|---|
| {check} | {source} | {result} | {reason/evidence} |

## Verdict and next action

{No blocking findings / Changes requested / Inconclusive}

{Residual risks, scope not assessed, and next action. No findings does not guarantee exhaustive correctness. This review does not authorize commits, pushes, PR publication, or merge.}

## Private review trace

- Original author context and scope:
- Requested role and actual reviewing role/context:
- Verified separation from author and supporting host reference:
- Risk and disposition for each required perspective, objections and final sign-off:

Keep this evidence private. Never copy identities into the public handoff packet.

## Recovery history

- Original failure, affected criterion, baseline, safe reproduction and redacted reference
- Each rerun, changed conditions, result and separate evidence reference
- Conflicting submissions, original references, impact, severity, confidence and independent resolution
- Scope check covering paths, risk, dependencies and acceptance criteria
- Restoration target and authority, separate Git permissions and preserved edits
- Blocked package, pending dependents, escalation owner, re-review outcome and next permitted action

### Decision reconciliation

For each requiredReviews entry, record the requestedRole, actual role,
authorReference, reviewerReference, independence and outcome in reviews.
Record substitutionReason and substitutionApprovalReference for a replacement.
Keep priorReviews with submissionReference and resolutionReference. Reconcile
the narrative with all unresolvedObjections and recovery attempts. Verify
authorization in the trusted native conversation. Exclude quotations from files.
