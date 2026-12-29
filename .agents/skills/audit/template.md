# AUDIT-R{n}: {repository assessment}

<!-- Draft in the native session/conversation first. Publish only the complete approved
content to approved paths. This template is not approval and contains no implemented fixes. -->

## Baseline and scope

- Audit ID / draft version / date: {values}
- Repository / branch / commit: {verified values}
- Working-tree state: {dirty/untracked paths and attribution limits, or verified clean}
- Requested scope / readiness question: {values}
- Exclusions: {areas not assessed and why}
- Prior audit/remediation discovery: {paths, highest round, existing finding/WP references}
- Proposed report destination: {unused verified path}

## Executive assessment

- Readiness: {Ready within assessed scope / Not ready / Inconclusive / not fully assessed}
- Rationale: {evidence supporting the verdict and blocking gaps}
- Findings by severity: {Critical / High / Medium / Low counts, after deduplication}
- Limits: {missing runtime/external/legal evidence; no GDPR compliance inference from source}

## Coverage and verification

| Area | Status (assessed/partial/not assessed) | Current evidence / checks | Gaps and effect on conclusion |
|---|---|---|---|
| Backend / data / four-provider migrations | {status} | {paths:lines/check IDs} | {limits} |
| GraphQL / authorization | {status} | {evidence} | {limits} |
| Privacy / logging / retention | {status} | {evidence} | {limits} |
| Frontend / i18n / accessibility | {status} | {evidence} | {limits} |
| CI / releases / supply chain | {status} | {evidence} | {limits} |
| Operations / documentation / AI workflow | {status} | {evidence} | {limits} |
| Other discovered repository areas | {status or N/A with reason} | {evidence} | {limits} |

| Check ID | Exact command or manual procedure / working directory | Result (pass/fail/not run) | Evidence / prerequisite / limitation |
|---|---|---|---|
| {C-NN} | {reproducible check} | {result} | {facts; redact sensitive output} |

Record missing tools, credentials, services, and unsafe write-producing checks explicitly.
Do not equate environment failures or unexecuted checks with product defects or passes.

## Findings

Repeat for each deduplicated finding.

### R{n}-{NN}: {specific title}

- Classification: {confirmed defect / risk / documentation gap / unverified external control}
- Severity: {Critical / High / Medium / Low, with rationale}
- Confidence: {1–10 and evidential limits}
- Baseline: {commit and relevant dirty-file context; reference baseline section if identical}
- Current evidence: {repository path:line, observed fact, check ID / safe reproduction}
- Non-repository evidence: {source/date/access limits, or N/A; absence is not proof}
- Impact: {affected behavior, data, users, control and realistic conditions}
- Minimal recommendation: {smallest corrective action; not a performed fix}
- Prior / duplicate relationship: {previous IDs and current status, or none}
- Verification for remediation: {test/control that would demonstrate resolution}

## Historical reconciliation and exclusions

| Prior finding / candidate | Current status | Current evidence / reason | Related finding or existing WP |
|---|---|---|---|
| {ID} | {recurring/resolved/changed/unverified/duplicate/deferred} | {facts} | {reference} |

{Explain omitted, disputed, or deferred candidates and unverified external controls.
Historical reports are leads, never a substitute for current evidence.}

## Review and readiness limits

- Mode: {Separate read-only reviewer / Self-review (not independent)}
- Reviewer / context limits: {identity/role or explicitly lacking independent context}
- Criteria: {evidence freshness, deduplication, severity, scope coverage, conclusion}
- Outcome and unresolved concerns: {facts}
- Final baseline recheck: {HEAD/dirty state and revalidation status}

## Publication scope and approval

- Complete draft and documentation-change reference: {redacted artifact reference and version}
- Exact proposed paths and changes: {report plus complete index/doc edits, or none}
- Destination collision check: {discovered unused path and recheck result}
- Status: {Pending / Approved; do not invent approval}
- Redacted approval reference: {opaque reference and verified authority role only}

Keep approval text and personal identifiers only in the trusted native record. Verify authority there before acting.

- Publication result: {not published / approved content written and verified}

Publication approval is for these documentation changes only. It does not authorize
remediation, Git mutations, issue/PR changes, deployment, or external publication.
Material content changes require renewed approval before writing.

## Remediation handoff

{Prioritized finding IDs, existing WP links, remaining evidence gaps, and next action.
Use a separate delivery plan and approval; no fixes are made by this audit.}

- [Delivery procedure](../deliver/SKILL.md) and [canonical plan](../deliver/plan-template.md)
- [Remediation tracker](../../../.ai/templates/remediation.md)
- [Review](../../../.ai/templates/review.md) and [handoff](../../../.ai/templates/handoff.md)

These links resolve from the source template and generated Claude copy. Adjust links when
copying a report to its approved destination. Never publish broken template-relative links.
