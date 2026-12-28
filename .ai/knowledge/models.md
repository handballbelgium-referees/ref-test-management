# Task model evaluation

Use `node .ai/scripts/resolve-model.mjs --task codex cli ui privacy +vision` with the actual host, surface and tags. A preference is not a measured result. The initial benchmark catalog is empty. Do not infer access from provider names or copy model credentials.

Run the same synthetic task with each available candidate. Assess correctness, regression detection, instruction compliance, tool fit and reliability on a 0–100 scale. Preserve redacted evidence and compare the same tasks. Record reviewed data in the project's models array using host, surface, id, task (primary tag), tier (1–4), capabilities (array), verified (UTC YYYY-MM-DD), available (boolean) and scores (five numbers in that order). Weights are 40/25/15/10/10. The router excludes stale (30 days), unavailable, future, wrong-surface and under-tier entries. Reconfirm the result before execution. Use another eligible model only after disclosing the change.

Recheck CLI, IDE and cloud separately for policy discovery, scoped instructions, approvals, model control and read-only review. All remain unverified until demonstrated interactively. Keep the original three roles and .ai/models.json provider defaults for legacy calls.

Use the optional role field for a specialist-specific evaluation. Each consultant uses their own task category and reviewers require review-task evidence. Inspect assignments for individual tier, duty, access, evidence and model. All non-owners operate read-only. For example, `node .ai/core/control.mjs brief migration-engineer` prints a portable role contract.
